#!/bin/bash
# Prueba de la guarda de producción de ensayo-restauracion-borg.sh, con un
# `docker` falso en el PATH que responde a `docker ps -a` y registra cada
# llamada. Sin Docker, sin red, sin Borg.
#
# Propiedades:
#  (1) si existe el contenedor caemanager-app o caemanager-db, el ensayo se
#      niega con código 3 ANTES de tocar nada (la única llamada a docker es `ps`);
#  (2) ENSAYO_PERMITIR_EN_SERVIDOR=1 lo levanta (prueba de que la guarda era lo
#      único que lo frenaba: el doble de docker hace fallar `network create` y el
#      ensayo aborta ahí, con un código que no es 3);
#  (3) nombres parecidos (caemanager-app-staging, caemanager-db2) NO disparan la
#      guarda: la comparación es por nombre exacto;
#  (4) trinquete estático, NO de comportamiento: la contraseña de login no vuelve
#      a pasarse con `-e VAR=valor` ni como argumento de `--data-urlencode`.
#      El comportamiento real (que no salga en `ps`) solo se comprobaría con Docker
#      y una app arrancada; esto solo impide reintroducir la forma que lo causó.
#  (5) trinquete estático (P1-F3 cerrada): la bandera de claves sin cifrar se
#      emite una sola vez y solo en la rama SIN --certificado-dp; con certificado
#      el ensayo arranca como los compose desplegados, sin ella.
#  (6) --certificado-dp: si el UID de la app en el contenedor (1654) no puede leer
#      los certificados o atravesar el directorio, sale con 2 ANTES de la fase 1
#      (sin llamadas a docker) y dice el chown/chmod que lo arregla;
#  (7) la cadencia se mide solo entre las copias de los últimos 8 días (con un `borg`
#      falso): un mensual lejano no la rompe y un día sin copia sí.
#
# Ejecutable a mano: bash scripts/ensayo-restauracion-borg.tests.sh
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="${ENSAYO_SCRIPT:-$SCRIPT_DIR/ensayo-restauracion-borg.sh}"
TMP_ROOT="$(mktemp -d)"
trap 'rm -rf "$TMP_ROOT"' EXIT
MOCK_BIN="$TMP_ROOT/bin"; mkdir -p "$MOCK_BIN"

cat > "$MOCK_BIN/docker" <<'EOF'
#!/bin/bash
echo "docker $*" >> "$LOG_DOCKER"
case "$1" in
  ps) printf '%s\n' ${ESC_CONTENEDORES:-}; exit "${ESC_PS_CODIGO:-0}" ;;
  network) exit 1 ;;   # el ensayo real llegaría hasta aquí; el doble lo detiene
esac
exit 0
EOF
chmod +x "$MOCK_BIN/docker"

# Un «backup ya extraído» mínimo: basta para que el ensayo llegue a `docker network create`.
BACKUP="$TMP_ROOT/backup"; mkdir -p "$BACKUP/dataprotection-keys" "$BACKUP/documentos"
echo "dump" > "$BACKUP/CaeManager.dump"
MARCA="$(date -u +%Y-%m-%dT%H-%M-%S)"

FALLOS=0; PRUEBAS=0
comprobar() {
  PRUEBAS=$((PRUEBAS + 1))
  if eval "$2"; then echo "  ok   $1"; else echo "  FALLO $1"; FALLOS=$((FALLOS + 1)); fi
}

# ejecutar NOMBRE [VAR=valor ...] -> $SALIDA, $CODIGO, $LOG_DOCKER
ejecutar() {
  local nombre="$1"; shift
  export LOG_DOCKER="$TMP_ROOT/$nombre.docker"; : > "$LOG_DOCKER"
  SALIDA=$(env PATH="$MOCK_BIN:$PATH" "$@" bash "$SCRIPT" --desde-dir "$BACKUP" --marca-backup "$MARCA" --sin-app ${ARGS_SCRIPT:-} 2>&1); CODIGO=$?
}
llamadas_docker() { grep -c '^docker' "$LOG_DOCKER"; }

for c in caemanager-app caemanager-db; do
  echo "== existe $c: se niega"
  ejecutar "guarda-$c" ESC_CONTENEDORES="$c otro"
  comprobar "sale con 3" '[ "$CODIGO" -eq 3 ]'
  comprobar "dice por qué" 'grep -q "existe el stack real" <<<"$SALIDA"'
  comprobar "la única llamada a docker fue ps" '[ "$(llamadas_docker)" -eq 1 ] && grep -q "^docker ps" "$LOG_DOCKER"'
done

echo "== ENSAYO_PERMITIR_EN_SERVIDOR=1: la guarda se levanta"
ejecutar permitido ESC_CONTENEDORES="caemanager-app" ENSAYO_PERMITIR_EN_SERVIDOR=1
comprobar "no sale con 3" '[ "$CODIGO" -ne 3 ]'
comprobar "llegó a crear la red (lo único que lo frenaba era la guarda)" 'grep -q "^docker network create" "$LOG_DOCKER"'

echo "== docker ps falla: no se sabe si está el stack, y se niega igual"
# Sin nombres y con código de error: antes el `|| true` lo leía como «no hay
# stack» y el ensayo seguía hasta crear la red.
ejecutar ps-falla ESC_CONTENEDORES="" ESC_PS_CODIGO=1
comprobar "sale con 3" '[ "$CODIGO" -eq 3 ]'
comprobar "dice por qué" 'grep -q "no se pudo consultar" <<<"$SALIDA"'
comprobar "no llegó a crear la red" '! grep -q "^docker network" "$LOG_DOCKER"'
# Una salida parcial con el stack dentro también se niega.
ejecutar ps-falla-parcial ESC_CONTENEDORES="caemanager-db" ESC_PS_CODIGO=1
comprobar "salida parcial y error: sale con 3" '[ "$CODIGO" -eq 3 ]'
# Con el permiso explícito sigue, pero lo dice.
ejecutar ps-falla-permitido ESC_CONTENEDORES="" ESC_PS_CODIGO=1 ENSAYO_PERMITIR_EN_SERVIDOR=1
comprobar "con permiso: no sale con 3" '[ "$CODIGO" -ne 3 ]'
comprobar "con permiso: avisa de que no sabe si está el stack" 'grep -q "se sigue sin saber si el stack real" <<<"$SALIDA"'

echo "== nombres parecidos: no disparan la guarda"
ejecutar parecidos ESC_CONTENEDORES="caemanager-app-staging caemanager-db2 xcaemanager-app"
comprobar "no sale con 3" '[ "$CODIGO" -ne 3 ]'
comprobar "llegó a crear la red" 'grep -q "^docker network create" "$LOG_DOCKER"'

echo "== trinquete estático: la contraseña de login no va en argv"
comprobar "sin docker exec -e ...CLAVE...=valor" '! grep -nE -- "-e +[A-Za-z_]*CLAVE[A-Za-z_]*=" "$SCRIPT"'
comprobar "sin --data-urlencode Entrada.Password=valor" '! grep -nE -- "--data-urlencode +\"Entrada\.Password=" "$SCRIPT"'
comprobar "la contraseña entra por stdin (Entrada.Password@-)" 'grep -q "Entrada\.Password@-" "$SCRIPT"'

comprobar "solo el migrador de la copia desechable declara la ausencia de lectores anteriores al corte 3" \
    '[ "$(grep -cF "talveg.inbound_04" "$SCRIPT")" -eq 1 ] && grep -F "PGOPTIONS=-c talveg.inbound_04=sin_anteriores_al_corte_3:caemanager" "$SCRIPT" | grep -q -- "--preparar-arranque"'

echo "== trinquete estático: con --certificado-dp, sin bandera de claves en claro"
comprobar "la bandera se emite una sola vez" '[ "$(grep -c "^[^#]*PermitirClavesSinCifrar" "$SCRIPT")" -eq 1 ]'
comprobar "y justo tras el else de la rama con certificado" 'grep -qx " *else" <<<"$(grep -B1 "^[^#]*PermitirClavesSinCifrar" "$SCRIPT" | head -1)"'

echo "== --certificado-dp: el UID 1654 de la app (no quien ejecuta el guion) debe poder leerlo"
# Propietario y modo se leen con `stat -c`; aquí el propietario es quien ejecuta la
# prueba (no 1654), así que cuentan los bits de «otros». Si la prueba corriera como
# 1654 contaría el propietario y los casos no significarían lo mismo.
if [ "$(id -u)" = "1654" ]; then
  echo "  (omitido: la prueba corre como UID 1654)"
else
  # crear_certs NOMBRE MODO_FICHEROS MODO_DIR -> $DIR_CERT con el par principal
  crear_certs() {
    DIR_CERT="$TMP_ROOT/$1"; mkdir -p "$DIR_CERT"
    echo crt > "$DIR_CERT/dataprotection.crt"; echo key > "$DIR_CERT/dataprotection.key"
    chmod "$2" "$DIR_CERT/dataprotection.crt" "$DIR_CERT/dataprotection.key"; chmod "$3" "$DIR_CERT"
  }

  crear_certs cert-600 600 750
  ARGS_SCRIPT="--certificado-dp $DIR_CERT" ejecutar cert-600
  comprobar "ficheros 600 de otro propietario: sale con 2" '[ "$CODIGO" -eq 2 ]'
  comprobar "nombra el fichero ilegible" 'grep -q "dataprotection.key  (el UID 1654 no puede leerlo)" <<<"$SALIDA"'
  comprobar "da el comando que lo arregla" 'grep -qF "sudo chown -R 1654:\$(id -g) $DIR_CERT; sudo chmod 750 $DIR_CERT; sudo chmod 440 $DIR_CERT/*" <<<"$SALIDA"'
  comprobar "antes de la fase 1: ni una llamada a docker" '[ "$(llamadas_docker)" -eq 0 ]'

  crear_certs cert-644 644 755
  ARGS_SCRIPT="--certificado-dp $DIR_CERT" ejecutar cert-644
  comprobar "ficheros 644 y directorio 755: no sale con 2" '[ "$CODIGO" -ne 2 ]'
  comprobar "y sigue hasta crear la red" 'grep -q "^docker network create" "$LOG_DOCKER"'

  crear_certs cert-dir-700 644 700
  ARGS_SCRIPT="--certificado-dp $DIR_CERT" ejecutar cert-dir-700
  comprobar "directorio 700 (sin x para otros): sale con 2" '[ "$CODIGO" -eq 2 ]'
  comprobar "dice que no puede atravesarlo" 'grep -q "no puede atravesarlo" <<<"$SALIDA"'

  crear_certs cert-anterior 644 755
  echo key > "$DIR_CERT/dataprotection-2026.key"; chmod 600 "$DIR_CERT/dataprotection-2026.key"
  echo crt > "$DIR_CERT/dataprotection-2026.crt"; chmod 644 "$DIR_CERT/dataprotection-2026.crt"
  ARGS_SCRIPT="--certificado-dp $DIR_CERT" ejecutar cert-anterior
  comprobar "un dataprotection-*.key anterior en 600: sale con 2" '[ "$CODIGO" -eq 2 ]'
  comprobar "nombra el anterior" 'grep -q "dataprotection-2026.key" <<<"$SALIDA"'
  comprobar "y no nombra el principal, que sí se lee" '! grep -q "dataprotection.key  " <<<"$SALIDA"'

  crear_certs cert-otro 644 755
  echo key > "$DIR_CERT/otro.key"; chmod 600 "$DIR_CERT/otro.key"
  ARGS_SCRIPT="--certificado-dp $DIR_CERT" ejecutar cert-otro
  comprobar "otros certificados del directorio (otro.key 600) no cuentan" '[ "$CODIGO" -ne 2 ]'

  crear_certs cert-huerfano 644 755
  echo key > "$DIR_CERT/dataprotection-viejo.key"; chmod 600 "$DIR_CERT/dataprotection-viejo.key"
  ARGS_SCRIPT="--certificado-dp $DIR_CERT" ejecutar cert-huerfano
  comprobar "un dataprotection-*.key sin su .crt (la app no lo usa) no cuenta" '[ "$CODIGO" -ne 2 ]'

  # Precedencia propietario > grupo > otros: un `stat` falso fija propietario, grupo y
  # modo (ESC_STAT_FICHERO / ESC_STAT_DIR = «uid gid modo») sin necesidad de ser root.
  export REAL_STAT="$(command -v stat)"
  cat > "$MOCK_BIN/stat" <<'EOF'
#!/bin/bash
if [ -n "${ESC_STAT_FICHERO:-}" ] && [[ "$*" == *"%u %g %a"* ]]; then
  if [ -d "${@: -1}" ]; then echo "${ESC_STAT_DIR:-0 0 755}"; else echo "$ESC_STAT_FICHERO"; fi
else
  exec "$REAL_STAT" "$@"
fi
EOF
  chmod +x "$MOCK_BIN/stat"
  crear_certs cert-precedencia 644 755
  # estat NOMBRE «uid gid modo» fichero  «uid gid modo» dir -> $CODIGO
  estat() { ARGS_SCRIPT="--certificado-dp $DIR_CERT" ejecutar "$1" ESC_STAT_FICHERO="$2" ESC_STAT_DIR="$3"; }

  estat prec-propietario "1654 0 400" "1654 0 500"
  comprobar "propietario 1654 con r (400) y dir r-x: no sale con 2" '[ "$CODIGO" -ne 2 ]'
  estat prec-grupo "0 1654 640" "0 1654 750"
  comprobar "root:1654 640 y dir 750 (lo que recomienda el compose): no sale con 2" '[ "$CODIGO" -ne 2 ]'
  estat prec-otros "0 0 604" "0 0 755"
  comprobar "otro propietario y grupo con «otros» r: no sale con 2" '[ "$CODIGO" -ne 2 ]'
  estat prec-propietario-070 "1654 0 070" "1654 0 500"
  comprobar "propietario 1654 sin r (070): solo cuentan sus bits, sale con 2" '[ "$CODIGO" -eq 2 ]'
  estat prec-grupo-604 "0 1654 604" "0 0 755"
  comprobar "grupo 1654 sin r (604): no vale «otros», sale con 2" '[ "$CODIGO" -eq 2 ]'
  estat prec-dir-grupo-sin-x "0 1654 640" "0 1654 640"
  comprobar "dir del grupo 1654 sin x (640): sale con 2" '[ "$CODIGO" -eq 2 ]'
  rm -f "$MOCK_BIN/stat"
fi

echo "== cadencia: el hueco se mide solo entre las copias diarias recientes (8 días)"
# Un `borg` falso: `list` imprime los archivos de ESC_ARCHIVOS y `extract` deja un
# «backup extraído» mínimo en el directorio actual. Con el docker falso, el ensayo
# se detiene en `network create`, después de registrar el resultado de la cadencia.
cat > "$MOCK_BIN/borg" <<'EOF'
#!/bin/bash
case "$1" in
  list) printf '%s\n' $ESC_ARCHIVOS ;;
  extract) echo dump > CaeManager.dump; mkdir -p dataprotection-keys documentos ;;
esac
exit 0
EOF
chmod +x "$MOCK_BIN/borg"

marca_hace() { date -u -d "$1 days ago 00:00:01" +%Y-%m-%dT%H-%M-%S; }
# archivos_diarios SALTADOS... -> los de hace 0..6 días (uno al día) menos los días saltados,
# más un mensual de hace 40 días (el hueco entre retenidos, de más de 5 semanas, no es cadencia).
archivos_diarios() {
  local d s lista="caemanager-$(marca_hace 40)"
  for d in 0 1 2 3 4 5 6; do
    for s in "$@"; do [ "$s" = "$d" ] && continue 2; done
    lista="$lista caemanager-$(marca_hace "$d")"
  done
  printf '%s' "$lista"
}
ejecutar_borg() {   # ejecutar_borg NOMBRE ARCHIVOS -> $SALIDA, $CODIGO
  local nombre="$1" archivos="$2"
  export LOG_DOCKER="$TMP_ROOT/$nombre.docker"; : > "$LOG_DOCKER"
  SALIDA=$(env PATH="$MOCK_BIN:$PATH" BORG_REPO=ssh://prueba BORG_PASSPHRASE=prueba \
      ESC_ARCHIVOS="$archivos" bash "$SCRIPT" --sin-app 2>&1); CODIGO=$?
}

ejecutar_borg cadencia-ok "$(archivos_diarios)"
comprobar "siete diarios y un mensual de hace 40 días: la cadencia diaria sale OK" 'grep -q "\[OK\] Hueco máximo entre copias diarias recientes" <<<"$SALIDA"'
comprobar "el hueco de 40 días no cuenta (24 h, no ~900 h)" 'grep -q "Hueco máximo entre copias diarias recientes.*24 h 0 min" <<<"$SALIDA"'
comprobar "llegó a crear la red (el ensayo siguió)" 'grep -q "^docker network create" "$LOG_DOCKER"'

ejecutar_borg cadencia-falta-un-dia "$(archivos_diarios 3)"
comprobar "falta la copia de un día: la cadencia diaria sale FALLO" 'grep -q "\[FALLO\] Hueco máximo entre copias diarias recientes" <<<"$SALIDA"'
comprobar "con 48 h de hueco" 'grep -q "Hueco máximo entre copias diarias recientes.*48 h 0 min" <<<"$SALIDA"'

ejecutar_borg cadencia-sin-datos "caemanager-$(marca_hace 40) caemanager-$(marca_hace 0)"
comprobar "con un solo archivo en la ventana no se calla: sale OMITIDO" 'grep -q "\[OMITIDO\] Hueco máximo entre copias diarias recientes" <<<"$SALIDA"'

echo "== trinquete estático: el hueco total entre retenidos no se llama cadencia"
comprobar "el resumen lo rotula informativo" 'grep -q "^echo \"Hueco entre retenidos: .*informativo, NO es cadencia" "$SCRIPT"'
comprobar "el resumen de RPO habla de copias diarias recientes" 'grep -q "hueco máximo entre copias diarias recientes: " "$SCRIPT"'

echo "== trinquete estático: el UID de la app sale a una constante"
comprobar "APP_UID_CONTENEDOR=1654 definido una vez" '[ "$(grep -c "^APP_UID_CONTENEDOR=1654$" "$SCRIPT")" -eq 1 ]'
comprobar "ningún 1654 literal fuera de la constante y de comentarios" '! grep -nE "^[^#]*1654" "$SCRIPT" | grep -v "APP_UID_CONTENEDOR=1654"'

echo "== copia cifrada de las claves: un listado que falla no da la copia por buena (revisión Codex de #2106, ronda 2)"
# La función se carga sola desde el guion y se ejerce con un `ls` falso que, en el
# directorio del archivo Borg, escribe una parte del listado y falla. Con
# `comm <(ls …) <(ls …)` ese fallo se perdía y salía «0 0»: copia al día, aunque le
# falta k2.xml. Mutación que lo pone en rojo: volver a comparar con `comm <(cd … && ls
# *.xml | sort) <(…)` sin capturar antes los listados.
DIR_CLAVES="$TMP_ROOT/claves"; mkdir -p "$DIR_CLAVES/archivo-claves" "$DIR_CLAVES/copia-claves" "$TMP_ROOT/bin-ls-falla"
: > "$DIR_CLAVES/archivo-claves/k1.xml"; : > "$DIR_CLAVES/archivo-claves/k2.xml"; : > "$DIR_CLAVES/copia-claves/k1.xml"
LS_REAL="$(command -v ls)"
cat > "$TMP_ROOT/bin-ls-falla/ls" <<SH
#!/bin/bash
if [[ "\$PWD" == */archivo-claves ]]; then echo k1.xml; exit 2; fi
exec "$LS_REAL" "\$@"
SH
chmod +x "$TMP_ROOT/bin-ls-falla/ls"
FUNCION_CLAVES="$(sed -n '/^contar_claves_distintas() {$/,/^}$/p' "$SCRIPT")"
comprobar "la función existe en el guion" '[ -n "$FUNCION_CLAVES" ]'
CONTEO=$(eval "$FUNCION_CLAVES"; contar_claves_distintas "$DIR_CLAVES/archivo-claves" "$DIR_CLAVES/copia-claves"); CODIGO=$?
comprobar "con los dos listados legibles cuenta la que falta en la copia (1 0)" '[ "$CODIGO" -eq 0 ] && [ "$CONTEO" = "1 0" ]'
CONTEO=$(eval "$FUNCION_CLAVES"; PATH="$TMP_ROOT/bin-ls-falla:$PATH"; contar_claves_distintas "$DIR_CLAVES/archivo-claves" "$DIR_CLAVES/copia-claves"); CODIGO=$?
comprobar "si el listado del archivo falla a medias, falla en vez de dar la copia al día" '[ "$CODIGO" -ne 0 ] && [ -z "$CONTEO" ]'
CONTEO=$(eval "$FUNCION_CLAVES"; contar_claves_distintas "$DIR_CLAVES/vacio-inexistente" "$DIR_CLAVES/copia-claves"); CODIGO=$?
comprobar "si el archivo no trae claves legibles, falla" '[ "$CODIGO" -ne 0 ] && [ -z "$CONTEO" ]'
comprobar "el paso 7/7 usa la función y registra FALLO si falla" 'grep -q "if ! conteo_claves=\$(contar_claves_distintas" "$SCRIPT"'

echo ""
echo "$PRUEBAS comprobaciones, $FALLOS fallo(s)"
[ "$FALLOS" -eq 0 ]
