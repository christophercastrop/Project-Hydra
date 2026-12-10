#!/usr/bin/env bash
# Tests de fuentes-ubuntu.sh con apt de verdad (apt-get indextargets, sin red y
# sin root) sobre un directorio temporal: sources.list, sources.list.d, la lista
# de espejos y el llavero son ficheros del test, y APT_CONFIG apunta apt a ellos.
#
# Casos: fichero vacío (actions/runner-images#15501), estrofa con Enabled: no,
# repositorio de terceros con la misma suite, Ubuntu definido en otro fichero,
# fuentes sanas, sin lista de espejos y sin llavero. Al final, dos mutaciones
# del guion que tienen que ponerlo en rojo: el pocket -security cambiado por
# -updates y un origen de terceros aceptado como si fuera Ubuntu.
set -uo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
guion="$dir/fuentes-ubuntu.sh"
codename=resolute
fallos=0

ok()   { echo "ok   $1"; }
mal()  { echo "FAIL $1"; fallos=$((fallos + 1)); }

# Prepara un apt aislado en $t y deja las variables del guion apuntando a él.
preparar() {
  t="$(mktemp -d)"
  mkdir -p "$t/parts" "$t/lists/partial"
  : > "$t/sources.list"
  : > "$t/parts/ubuntu.sources"
  echo "http://azure.archive.ubuntu.com/ubuntu/" > "$t/apt-mirrors.txt"
  echo "llavero de prueba" > "$t/llavero.gpg"
  cat > "$t/apt.conf" <<EOF
Dir::Etc::sourcelist "$t/sources.list";
Dir::Etc::sourceparts "$t/parts";
Dir::State::lists "$t/lists";
EOF
}
ejecutar() {
  APT_CONFIG="$t/apt.conf" FUENTES_UBUNTU="$t/parts/ubuntu.sources" \
    ESPEJOS_UBUNTU="$t/apt-mirrors.txt" LLAVERO_UBUNTU="$t/llavero.gpg" SUDO="" \
    bash "${1:-$guion}" "$codename" > "$t/salida" 2>&1
}
indices() {
  APT_CONFIG="$t/apt.conf" apt-get indextargets --no-release-info \
    --format '$(TARGET_OF) $(IDENTIFIER) $(RELEASE) $(SITE)' | sort -u
}
estrofa_sana() { # $1 = URI
  printf '%s\n' 'Types: deb' "URIs: $1" "Suites: ${codename} ${codename}-updates ${codename}-backports" \
    'Components: main universe restricted multiverse' "Signed-By: $t/llavero.gpg" '' \
    'Types: deb' "URIs: $1" "Suites: ${codename}-security" \
    'Components: main universe restricted multiverse' "Signed-By: $t/llavero.gpg"
}
rehecho_bien() { # el guion terminó bien y apt ve Ubuntu y security por el mirror+file
  local i
  i="$(indices)"
  grep -qxF "deb Packages ${codename} mirror+file:$t/apt-mirrors.txt" <<< "$i" \
    && grep -qxF "deb Packages ${codename}-security mirror+file:$t/apt-mirrors.txt" <<< "$i" \
    && [ "$(grep -c "^Signed-By: $t/llavero.gpg\$" "$t/parts/ubuntu.sources")" = 2 ]
}

# 1. ubuntu.sources vacío (#15501): se rehace y apt ve Ubuntu y security.
preparar
if ejecutar && rehecho_bien; then ok "vacío: se rehace"; else mal "vacío: se rehace"; cat "$t/salida"; fi
rm -rf "$t"

# 2. Estrofa de Ubuntu con Enabled: no: no cuenta como fuente.
preparar
estrofa_sana "mirror+file:$t/apt-mirrors.txt" | sed 's/^Types: deb$/Types: deb\nEnabled: no/' > "$t/parts/ubuntu.sources"
if ejecutar && rehecho_bien; then ok "Enabled: no: se rehace"; else mal "Enabled: no: se rehace"; cat "$t/salida"; fi
rm -rf "$t"

# 3. Repositorio de terceros activo con la misma suite: no es Ubuntu.
preparar
echo "deb [arch=amd64] https://packages.microsoft.com/ubuntu/26.04/prod ${codename} main" > "$t/sources.list"
if ejecutar && rehecho_bien; then ok "terceros: no cuenta como Ubuntu"; else mal "terceros: no cuenta como Ubuntu"; cat "$t/salida"; fi
rm -rf "$t"

# 4. Ubuntu ya definido en otro fichero: no se escribe nada (sin duplicados).
preparar
echo "deb http://us-west-2.ec2.archive.ubuntu.com/ubuntu/ ${codename} main" > "$t/parts/otro.list"
if ejecutar && [ ! -s "$t/parts/ubuntu.sources" ]; then ok "Ubuntu en otro fichero: no escribe"; else mal "Ubuntu en otro fichero: no escribe"; cat "$t/salida"; fi
rm -rf "$t"

# 5. Fuentes sanas (security.ubuntu.com y archive): no se tocan.
preparar
estrofa_sana "http://archive.ubuntu.com/ubuntu/" > "$t/parts/ubuntu.sources"
antes="$(cat "$t/parts/ubuntu.sources")"
if ejecutar && [ "$(cat "$t/parts/ubuntu.sources")" = "$antes" ]; then ok "sanas: no se tocan"; else mal "sanas: no se tocan"; cat "$t/salida"; fi
rm -rf "$t"

# 6. Sin lista de espejos: base de Azure, que apt reconoce como Ubuntu.
preparar
rm -f "$t/apt-mirrors.txt"
if ejecutar && grep -qxF "deb Packages ${codename}-security http://azure.archive.ubuntu.com/ubuntu" <<< "$(indices)"; then
  ok "sin apt-mirrors: Azure"; else mal "sin apt-mirrors: Azure"; cat "$t/salida"; fi
rm -rf "$t"

# 7. Sin llavero: falla cerrada y no escribe.
preparar
rm -f "$t/llavero.gpg"
if ! ejecutar && [ ! -s "$t/parts/ubuntu.sources" ]; then ok "sin llavero: falla sin escribir"; else mal "sin llavero: falla sin escribir"; cat "$t/salida"; fi
rm -rf "$t"

# Mutaciones: cada una tiene que hacer fallar el guion en el caso que la detecta.
mutar() { # $1 = expresión de sed; imprime la ruta del mutante o falla si no cambió nada
  local mutante
  mutante="$(mktemp)"
  sed -E "$1" "$guion" > "$mutante"
  if cmp -s "$mutante" "$guion"; then rm -f "$mutante"; return 1; fi
  echo "$mutante"
}

# M1. -security cambiado por -updates en la estrofa de security: apt deja de
# ver security y el guion tiene que fallar.
preparar
if m="$(mutar 's/"Suites: \$\{codename\}-security"/"Suites: ${codename}-updates"/')"; then
  if ! ejecutar "$m" && grep -qF "apt sigue sin ver Ubuntu para ${codename} y ${codename}-security" "$t/salida"; then ok "mutación -security→-updates: rojo"; else mal "mutación -security→-updates: sigue en verde"; fi
  rm -f "$m"
else
  mal "mutación -security→-updates: no se aplicó"
fi
rm -rf "$t"

# M2. Cualquier origen cuenta como Ubuntu: con solo un repositorio de terceros,
# el guion se saltaría la reparación y apt seguiría sin Ubuntu.
preparar
echo "deb [arch=amd64] https://packages.microsoft.com/ubuntu/26.04/prod ${codename} main" > "$t/sources.list"
if m="$(mutar 's/^    \[\[ "\$sitio" =~ .*$/    return 0/')"; then
  ejecutar "$m"
  if rehecho_bien; then mal "mutación terceros-como-Ubuntu: sigue en verde"; else ok "mutación terceros-como-Ubuntu: rojo"; fi
  rm -f "$m"
else
  mal "mutación terceros-como-Ubuntu: no se aplicó"
fi
rm -rf "$t"

echo "fallos=$fallos"
[ "$fallos" = 0 ]
