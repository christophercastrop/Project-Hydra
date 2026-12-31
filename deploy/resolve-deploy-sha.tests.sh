#!/bin/bash
# Prueba de mutación de resolve-deploy-sha.sh, sin Docker ni el VPS real:
# un repo git en un directorio temporal hace de "origin" y de working tree.
#
# La propiedad que importa de verdad no es "despliega" — es que un SHA
# aprobado siga siendo el que se despliega aunque main avance mientras tanto:
#
#   workflow pide SHA A
#   main avanza a SHA B
#   -> la máquina debe seguir desplegando A, no B
#
# Corre en CI (ver .github/workflows/ci.yml, job deploy-script-tests) sobre
# cada PR que toque deploy/resolve-deploy-sha.sh o deploy/ci-deploy.sh.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# Invocado como `bash <script>` (no directamente) para no depender de que el
# bit ejecutable sobreviva al checkout — se ha visto perder en Windows.
RESOLVER=(bash "$SCRIPT_DIR/resolve-deploy-sha.sh")

TMP_ROOT="$(mktemp -d)"
trap 'rm -rf "$TMP_ROOT"' EXIT

ORIGIN_DIR="$TMP_ROOT/origin.git"
WORK_DIR="$TMP_ROOT/trabajo"

git init --quiet --bare "$ORIGIN_DIR"

git init --quiet "$WORK_DIR"
git -C "$WORK_DIR" config user.email "test@example.com"
git -C "$WORK_DIR" config user.name "Test"
git -C "$WORK_DIR" config commit.gpgsign false
git -C "$WORK_DIR" remote add origin "$ORIGIN_DIR"

FALLOS=0
PRUEBAS=0

assert_eq() {
  local descripcion="$1" esperado="$2" real="$3"
  PRUEBAS=$((PRUEBAS + 1))
  if [[ "$esperado" != "$real" ]]; then
    echo "FALLO: $descripcion — esperado '$esperado', obtenido '$real'" >&2
    FALLOS=$((FALLOS + 1))
  else
    echo "OK: $descripcion"
  fi
}

assert_fails() {
  local descripcion="$1"; shift
  PRUEBAS=$((PRUEBAS + 1))
  if "$@" >"$TMP_ROOT/salida" 2>&1; then
    echo "FALLO: $descripcion — se esperaba que el comando fallara y tuvo éxito" >&2
    FALLOS=$((FALLOS + 1))
  else
    echo "OK: $descripcion"
  fi
}

# Antecesores de main: sin previa y con los ficheros pero sin invocarla.
git -C "$WORK_DIR" commit --quiet --allow-empty -m "antes de la previa"
SIN_PREVIA="$(git -C "$WORK_DIR" rev-parse HEAD)"
mkdir -p "$WORK_DIR/deploy/bootstrap"
cp -r "$SCRIPT_DIR"/{previa,comprobacion-previa.sh,volcado-logs.sh,resolve-deploy-sha.sh} "$WORK_DIR/deploy/"
cp "$SCRIPT_DIR/relevo-app.sh" "$WORK_DIR/deploy/"
git -C "$WORK_DIR" add deploy
git -C "$WORK_DIR" commit --quiet -m "sin instalador de la previa"
SIN_INSTALADOR="$(git -C "$WORK_DIR" rev-parse HEAD)"
cp "$SCRIPT_DIR/bootstrap/comprobacion-previa.sql" "$WORK_DIR/deploy/bootstrap/"
sed '/^    comprobar_previa /d' "$SCRIPT_DIR/relevo-app.sh" > "$WORK_DIR/deploy/relevo-app.sh"
git -C "$WORK_DIR" add deploy
git -C "$WORK_DIR" commit --quiet -m "previa desconectada"
SIN_LLAMADA="$(git -C "$WORK_DIR" rev-parse HEAD)"
sed '/^    if ! comprobar_base .* posterior /,/^    fi$/d' "$SCRIPT_DIR/relevo-app.sh" > "$WORK_DIR/deploy/relevo-app.sh"
git -C "$WORK_DIR" add deploy
git -C "$WORK_DIR" commit --quiet -m "sin comprobación posterior"
SIN_POSTERIOR="$(git -C "$WORK_DIR" rev-parse HEAD)"
sed 's/ posterior "\$nueva" transitoria;/ posterior "$nueva";/' "$SCRIPT_DIR/relevo-app.sh" > "$WORK_DIR/deploy/relevo-app.sh"
git -C "$WORK_DIR" add deploy
git -C "$WORK_DIR" commit --quiet -m "posterior sin retirada transitoria"
SIN_RETIRADA="$(git -C "$WORK_DIR" rev-parse HEAD)"
cp "$SCRIPT_DIR/relevo-app.sh" "$WORK_DIR/deploy/"
sed 's/ = transitoria / = anterior /g' "$SCRIPT_DIR/comprobacion-previa.sh" > "$WORK_DIR/deploy/comprobacion-previa.sh"
git -C "$WORK_DIR" add deploy
git -C "$WORK_DIR" commit --quiet -m "la comprobación no admite la llamada del relevo"
SIN_TRANSITORIA="$(git -C "$WORK_DIR" rev-parse HEAD)"
cp "$SCRIPT_DIR/comprobacion-previa.sh" "$WORK_DIR/deploy/"
git -C "$WORK_DIR" add deploy

# --- Preparación: commit A en main, luego commit B (main "avanza") ---
echo "a" > "$WORK_DIR/archivo.txt"
git -C "$WORK_DIR" add archivo.txt
git -C "$WORK_DIR" commit --quiet -m "commit A"
SHA_A="$(git -C "$WORK_DIR" rev-parse HEAD)"
git -C "$WORK_DIR" branch -M main
git -C "$WORK_DIR" push --quiet origin main

echo "b" > "$WORK_DIR/archivo.txt"
git -C "$WORK_DIR" add archivo.txt
git -C "$WORK_DIR" commit --quiet -m "commit B"
SHA_B="$(git -C "$WORK_DIR" rev-parse HEAD)"
git -C "$WORK_DIR" push --quiet origin main

for anterior in "$SIN_PREVIA" "$SIN_INSTALADOR" "$SIN_LLAMADA" "$SIN_POSTERIOR" "$SIN_RETIRADA" "$SIN_TRANSITORIA"; do
  assert_fails "un SHA de main sin las dos comprobaciones no sustituye los guiones" "${RESOLVER[@]}" "$WORK_DIR" "$anterior"
  assert_eq "conserva el checkout tras el rechazo" "$SHA_B" "$(git -C "$WORK_DIR" rev-parse HEAD)"
done

# --- Prueba 1 (la que importa): pedir A cuando origin/main ya está en B ---
"${RESOLVER[@]}" "$WORK_DIR" "$SHA_A"
HEAD_TRAS_RESOLVER="$(git -C "$WORK_DIR" rev-parse HEAD)"
assert_eq "pide SHA_A con origin/main ya avanzado a SHA_B -> despliega A, no B" \
  "$SHA_A" "$HEAD_TRAS_RESOLVER"

# --- Prueba 2: pedir B (el más reciente) sigue funcionando ---
"${RESOLVER[@]}" "$WORK_DIR" "$SHA_B"
HEAD_TRAS_RESOLVER_B="$(git -C "$WORK_DIR" rev-parse HEAD)"
assert_eq "pide SHA_B (el más reciente) -> despliega B" \
  "$SHA_B" "$HEAD_TRAS_RESOLVER_B"

# --- Prueba 3: SHA con formato inválido se rechaza sin tocar el working tree ---
assert_fails "rechaza un SHA corto (abreviado)" "${RESOLVER[@]}" "$WORK_DIR" "${SHA_A:0:7}"
assert_fails "rechaza un SHA con caracteres no hexadecimales" "${RESOLVER[@]}" "$WORK_DIR" "g0000000000000000000000000000000000000"
assert_fails "rechaza intento de inyección de comando" "${RESOLVER[@]}" "$WORK_DIR" "; rm -rf / #"

# --- Prueba 4: SHA bien formado pero inexistente se rechaza, no revienta ---
assert_fails "rechaza un SHA de 40 hex bien formado pero inexistente" \
  "${RESOLVER[@]}" "$WORK_DIR" "0000000000000000000000000000000000000000"

# --- Prueba 5: SHA real pero de una rama nunca mergeada a main se rechaza ---
git -C "$WORK_DIR" checkout --quiet -b rama-no-mergeada
echo "c" > "$WORK_DIR/archivo.txt"
git -C "$WORK_DIR" add archivo.txt
git -C "$WORK_DIR" commit --quiet -m "commit fuera de main"
SHA_FUERA_DE_MAIN="$(git -C "$WORK_DIR" rev-parse HEAD)"
git -C "$WORK_DIR" push --quiet origin rama-no-mergeada
git -C "$WORK_DIR" checkout --quiet main

assert_fails "rechaza un commit real que no es ancestro de origin/main" \
  "${RESOLVER[@]}" "$WORK_DIR" "$SHA_FUERA_DE_MAIN"

# --- Prueba 6: etiquetas `main` y `origin/main` no sustituyen a la rama ---
# El commit nuevo entra desde otro clon: el de trabajo solo lo ve si trae la rama.
git -C "$WORK_DIR" push --quiet origin "$SHA_A:refs/tags/main" "$SHA_A:refs/tags/origin/main"
OTRO_DIR="$TMP_ROOT/otro"
git init --quiet "$OTRO_DIR"
git -C "$OTRO_DIR" fetch --quiet "$ORIGIN_DIR" refs/heads/main
git -C "$OTRO_DIR" checkout --quiet --detach FETCH_HEAD
git -C "$OTRO_DIR" -c user.name=Test -c user.email=test@example.com commit --quiet --allow-empty -m "commit D"
SHA_D="$(git -C "$OTRO_DIR" rev-parse HEAD)"
git -C "$OTRO_DIR" push --quiet "$ORIGIN_DIR" HEAD:refs/heads/main
"${RESOLVER[@]}" "$WORK_DIR" "$SHA_D" || true
assert_eq "con etiquetas main y origin/main en el remoto -> despliega el commit nuevo de la rama" \
  "$SHA_D" "$(git -C "$WORK_DIR" rev-parse HEAD)"
# Aunque la etiqueta ya estuviera en el clon.
git -C "$WORK_DIR" tag origin/main "$SHA_A"
git -C "$WORK_DIR" checkout --quiet --detach "$SHA_A"
"${RESOLVER[@]}" "$WORK_DIR" "$SHA_D" || true
assert_eq "con una etiqueta origin/main local -> compara con la rama" \
  "$SHA_D" "$(git -C "$WORK_DIR" rev-parse HEAD)"

echo
echo "$PRUEBAS pruebas, $FALLOS fallos"
[[ "$FALLOS" -eq 0 ]]
