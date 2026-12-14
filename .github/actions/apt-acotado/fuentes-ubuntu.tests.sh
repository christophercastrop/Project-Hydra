#!/usr/bin/env bash
# Tests de fuentes-ubuntu.sh con apt de verdad (apt-get indextargets, sin red y
# sin root) sobre un directorio temporal: sources.list, sources.list.d, la lista
# de espejos y el llavero son ficheros del test, y APT_CONFIG apunta apt a ellos.
# Los casos de composición ejecutan el desvío, la limpieza y la reescritura
# de espejo de action.yml.
#
# Casos: fichero vacío (actions/runner-images#15501), estrofa con Enabled: no,
# repositorio de terceros con las mismas suites, Ubuntu entero en otro fichero,
# solo una de las dos suites en otro fichero, fuentes sanas con archive y
# security.ubuntu.com, fuentes ya en un espejo de reserva, sin lista de espejos
# y sin llavero. Al final, dos mutaciones del guion que tienen que ponerlo en
# rojo: el pocket -security cambiado por -updates y un origen de terceros
# aceptado como si fuera Ubuntu.
set -uo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
guion="$dir/fuentes-ubuntu.sh"
codename=resolute
reserva=https://mirrors.edge.kernel.org/ubuntu/
fallos=0

ok()  { echo "ok   $1"; }
mal() { echo "FAIL $1"; fallos=$((fallos + 1)); }

# Bloques de la acción. Un cambio de formato no debe dejar un caso vacío.
apuntar="$(sed -n '/^        apuntar_fuentes_a() {$/,/^        }$/p' "$dir/action.yml" | sed -E 's/^        //')"
[ -n "$apuntar" ] || { echo "FAIL no se encontró apuntar_fuentes_a en action.yml"; exit 1; }
desvio="$(sed -n '/^        printf /,/^          | sudo tee "\$conf_fuentes" /p' "$dir/action.yml")"
[[ "$desvio" == *'| sudo tee "$conf_fuentes" > /dev/null || exit 1' ]] || { echo "FAIL no se encontró el desvío en action.yml"; exit 1; }
limpiar="$(sed -n '/^        limpiar_fuentes() {$/,/^        }$/p' "$dir/action.yml")"
[[ "$limpiar" == *'        }' ]] || { echo "FAIL no se encontró limpiar_fuentes en action.yml"; exit 1; }

# Prepara un apt aislado en $t y deja las variables del guion apuntando a él.
preparar() {
  t="$(mktemp -d)"
  mkdir -p "$t/parts" "$t/lists/partial"
  : > "$t/sources.list"
  : > "$t/parts/ubuntu.sources"
  echo "http://azure.archive.ubuntu.com/ubuntu/" > "$t/apt-mirrors.txt"
  echo "llavero de prueba" > "$t/llavero.gpg"
  espejo="mirror+file:$t/apt-mirrors.txt"
  cat > "$t/apt.conf" <<EOF
Dir::Etc::sourcelist "$t/sources.list";
Dir::Etc::sourceparts "$t/parts";
Dir::State::lists "$t/lists";
EOF
}
ejecutar() { # [$1 = guion, $2 = destino]; deja la salida en $t/salida y devuelve su código
  APT_CONFIG="$t/apt.conf" FUENTES_UBUNTU="${2:-$t/parts/ubuntu.sources}" \
    ESPEJOS_UBUNTU="$t/apt-mirrors.txt" LLAVERO_UBUNTU="$t/llavero.gpg" SUDO="" \
    bash "${1:-$guion}" "$codename" > "$t/salida" 2>&1
}
# La reescritura de la acción tras «Azure no responde», sobre las fuentes de $t.
apuntar_a() {
  ( sudo() { "$@"; }; fuentes="$t/parts/ubuntu.sources"; eval "$apuntar"; apuntar_fuentes_a "$1" ) >> "$t/salida" 2>&1
}
indices() {
  APT_CONFIG="$t/apt.conf" apt-get indextargets --no-release-info \
    --format '$(TARGET_OF) $(IDENTIFIER) $(RELEASE) $(SITE)' | sort -u
}
ve() { # $1 = suite, $2 = sitio: apt descargaría los paquetes de esa suite de ese sitio
  grep -qxF "deb Packages $1 $2" <<< "$(indices)"
}
estrofas() { # $1 = URI principal, $2 = URI de security
  printf '%s\n' 'Types: deb' "URIs: $1" "Suites: ${codename} ${codename}-updates ${codename}-backports" \
    'Components: main universe restricted multiverse' "Signed-By: $t/llavero.gpg" '' \
    'Types: deb' "URIs: $2" "Suites: ${codename}-security" \
    'Components: main universe restricted multiverse' "Signed-By: $t/llavero.gpg"
}
uris()   { grep -c '^URIs:' "$t/parts/ubuntu.sources"; }
firmas() { grep -c "^Signed-By: $t/llavero.gpg\$" "$t/parts/ubuntu.sources"; }
rehecho_entero() { # las dos estrofas, por el mirror+file y firmadas
  ve "$codename" "$espejo" && ve "${codename}-security" "$espejo" && [ "$(uris)" = 2 ] && [ "$(firmas)" = 2 ]
}
caso() { # $1 = nombre, $2 = condición (se evalúa); muestra la salida si falla
  if eval "$2"; then ok "$1"; else mal "$1"; sed 's/^/     | /' "$t/salida"; fi
  rm -rf "$t"
}
terceros="https://packages.microsoft.com/ubuntu/26.04/prod"

# 1. ubuntu.sources vacío (#15501): se rehace entero. Después la acción lo
#    lleva a un espejo de reserva, y una segunda pasada no reconstruye nada.
preparar
caso "vacío: se escribe sin avisos, va a la reserva y una segunda pasada no toca nada" \
  'ejecutar && ! grep -q "::warning::" "$t/salida" && rehecho_entero \
   && apuntar_a "$reserva" && ve "${codename}-security" "${reserva%/}" \
   && antes="$(cat "$t/parts/ubuntu.sources")" && ejecutar && [ "$(cat "$t/parts/ubuntu.sources")" = "$antes" ]'

# 2. Estrofas de Ubuntu con Enabled: no: no cuentan como fuente.
preparar
estrofas "$espejo" "$espejo" | sed 's/^Types: deb$/Types: deb\nEnabled: no/' > "$t/parts/ubuntu.sources"
caso "Enabled: no: se rehace" 'ejecutar && rehecho_entero'

# 3. Repositorio de terceros activo con las mismas suites: no es Ubuntu.
preparar
printf 'deb %s %s main\ndeb %s %s-security main\n' "$terceros" "$codename" "$terceros" "$codename" > "$t/sources.list"
caso "terceros: no cuentan como Ubuntu" 'ejecutar && rehecho_entero'

# 4. Ubuntu entero en otro fichero: no se escribe nada, y la reescritura de la
#    acción sigue sin abortar.
preparar
printf 'deb http://us-west-2.ec2.archive.ubuntu.com/ubuntu/ %s main\ndeb http://security.ubuntu.com/ubuntu/ %s-security main\n' \
  "$codename" "$codename" > "$t/parts/otro.list"
caso "Ubuntu en otro fichero: no escribe y la acción no aborta" \
  'ejecutar && [ ! -s "$t/parts/ubuntu.sources" ] && apuntar_a "$reserva" && ve "$codename" http://us-west-2.ec2.archive.ubuntu.com/ubuntu'

# 5. Solo -security en otro fichero: se escribe solo la estrofa principal.
preparar
printf 'deb http://security.ubuntu.com/ubuntu/ %s-security main\n' "$codename" > "$t/parts/otro.list"
caso "solo security en otro fichero: escribe solo la principal" \
  'ejecutar && [ "$(uris)" = 1 ] && [ "$(firmas)" = 1 ] && ! grep -q -- "-security" "$t/parts/ubuntu.sources" \
   && ve "$codename" "$espejo" && ve "${codename}-security" http://security.ubuntu.com/ubuntu'

# 6. Solo el codename en otro fichero: no basta; se escribe solo security.
preparar
printf 'deb http://archive.ubuntu.com/ubuntu/ %s main\n' "$codename" > "$t/parts/otro.list"
caso "solo el codename en otro fichero: escribe solo security" \
  'ejecutar && [ "$(uris)" = 1 ] && [ "$(firmas)" = 1 ] && grep -qx "Suites: ${codename}-security" "$t/parts/ubuntu.sources" \
   && ve "${codename}-security" "$espejo" && ! ve "$codename" "$espejo"'

# 7. Fuentes sanas con archive y security.ubuntu.com: no se tocan.
preparar
estrofas http://archive.ubuntu.com/ubuntu/ http://security.ubuntu.com/ubuntu/ > "$t/parts/ubuntu.sources"
antes="$(cat "$t/parts/ubuntu.sources")"
caso "sanas con archive y security.ubuntu.com: no se tocan" \
  'ejecutar && [ "$(cat "$t/parts/ubuntu.sources")" = "$antes" ] && ! grep -q "::warning::" "$t/salida"'

# 8. Fuentes ya en un espejo de reserva de elegir-espejo.sh: no se tocan.
preparar
estrofas "$reserva" "$reserva" > "$t/parts/ubuntu.sources"
antes="$(cat "$t/parts/ubuntu.sources")"
caso "en un espejo de reserva: no se tocan" \
  'ejecutar && [ "$(cat "$t/parts/ubuntu.sources")" = "$antes" ] && ! grep -q "::warning::" "$t/salida"'

# 9. Sin lista de espejos: base de Azure, que apt reconoce como Ubuntu.
preparar
rm -f "$t/apt-mirrors.txt"
caso "sin apt-mirrors: Azure" \
  'ejecutar && ve "${codename}-security" http://azure.archive.ubuntu.com/ubuntu && [ "$(firmas)" = 2 ]'

# 10. Sin llavero: falla cerrada y no escribe.
preparar
rm -f "$t/llavero.gpg"
caso "sin llavero: falla sin escribir" \
  '! ejecutar && [ ! -s "$t/parts/ubuntu.sources" ] && grep -qF "No está el llavero" "$t/salida"'

# 11. Cada entrada de Microsoft delata la pérdida de una de las dos directivas.
probar_desvio() (
  sudo() { "$@"; }
  local activos
  carpeta="$t/ci-ubuntu"
  fuentes="$carpeta/ubuntu.sources"
  conf_fuentes="$t/apt.conf.d/zz-99-ci-apt-acotado-fuentes"
  mkdir "$carpeta" "$t/apt.conf.d" || return 1
  printf 'Dir::Etc::parts "%s/apt.conf.d";\nDir::Etc::main "/dev/null";\n' "$t" >> "$t/apt.conf"
  printf 'deb %s %s main\n' "$terceros" "$codename" > "$t/sources.list"
  printf 'deb %s %s-security main\n' "$terceros" "$codename" > "$t/parts/terceros.list"
  ve "$codename" "$terceros" && ve "${codename}-security" "$terceros" || return 1

  eval "$desvio" && eval "$limpiar" || return 1
  ejecutar "$guion" "$fuentes" && activos="$(indices)" || return 1
  echo "$activos" >> "$t/salida"
  grep -qxF "deb Packages $codename $espejo" <<< "$activos" \
    && grep -qxF "deb Packages ${codename}-security $espejo" <<< "$activos" \
    && ! grep -Fq packages.microsoft.com <<< "$activos" \
    && APT_CONFIG="$t/apt.conf" apt-config dump | grep -ixF 'APT::Get::List-Cleanup "false";' > /dev/null \
    && limpiar_fuentes && [ ! -e "$conf_fuentes" ] && [ ! -e "$carpeta" ]
)
preparar
caso "desvío: solo Ubuntu, sin purgar otros índices y sin restos al limpiar" 'probar_desvio'

# Mutaciones: el mutante va en un directorio propio junto a elegir-espejo.sh.
mutar() { # $1 = expresión de sed; imprime la ruta del mutante o falla si no cambió nada
  local d
  d="$(mktemp -d)"
  cp "$dir/elegir-espejo.sh" "$d/"
  sed -E "$1" "$guion" > "$d/fuentes-ubuntu.sh"
  if cmp -s "$d/fuentes-ubuntu.sh" "$guion"; then rm -rf "$d"; return 1; fi
  echo "$d/fuentes-ubuntu.sh"
}

# M1. -security cambiado por -updates en la estrofa de security: apt deja de
# ver security y el guion tiene que fallar con ese diagnóstico.
preparar
if m="$(mutar 's/"Suites: \$\{codename\}-security"/"Suites: ${codename}-updates"/')"; then
  caso "mutación -security→-updates: rojo con su diagnóstico" \
    '! ejecutar "$m" && grep -qF "apt sigue sin ver Ubuntu para ${codename} y ${codename}-security" "$t/salida"'
  rm -rf "$(dirname "$m")"
else
  mal "mutación -security→-updates: no se aplicó"; rm -rf "$t"
fi

# M2. Cualquier origen cuenta como Ubuntu: con solo un repositorio de terceros,
# el mutante sale con 0 sin escribir nada ni avisar, y apt sigue sin Ubuntu.
# El original, en el mismo caso, rehace las fuentes (caso 3).
preparar
printf 'deb %s %s main\ndeb %s %s-security main\n' "$terceros" "$codename" "$terceros" "$codename" > "$t/sources.list"
if m="$(mutar 's/^  \[ "\$1" = "mirror\+file:\$\{espejos\}" \] && return 0$/  return 0/')"; then
  caso "mutación terceros-como-Ubuntu: se salta la reparación (sale 0, no escribe, apt sin Ubuntu)" \
    'ejecutar "$m" && [ ! -s "$t/parts/ubuntu.sources" ] && ! grep -q "::warning::" "$t/salida" && ! ve "$codename" "$espejo"'
  rm -rf "$(dirname "$m")"
else
  mal "mutación terceros-como-Ubuntu: no se aplicó"; rm -rf "$t"
fi

echo "fallos=$fallos"
[ "$fallos" = 0 ]
