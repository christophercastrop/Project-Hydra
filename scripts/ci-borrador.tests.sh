#!/bin/bash
# Prueba de lo que hace la CI con una PR en borrador (ver BORRADOR en la cabecera
# de ci.yml): lo caro no corre, y ningún check obligatorio que no haya corrido
# puede quedar en verde ni saltado, porque GitHub da por aprobado un obligatorio
# saltado. Lee los dos workflows reales; no valida la semántica de GitHub
# Actions, solo que las piezas de las que depende la regla siguen escritas. Los
# guiones de los dos agregadores se ejecutan con BORRADOR=true en
# ci-exigir-dependencias.tests.sh y codeql-resultado.tests.sh.
set -uo pipefail

RAIZ="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# No se llaman CI ni SEG a secas: GitHub Actions exporta CI=true, y asignar el texto a
# una variable exportada lo mete en el entorno de cada orden («Argument list too long»).
TEXTO_CI="$(tr -d '\r' < "${CI_YML:-$RAIZ/.github/workflows/ci.yml}")"
TEXTO_SEG="$(tr -d '\r' < "${SEGURIDAD_YML:-$RAIZ/.github/workflows/seguridad-codigo.yml}")"
PRUEBAS=0
FALLOS=0
igual() {
  PRUEBAS=$((PRUEBAS + 1))
  if [[ "$2" == "$3" ]]; then echo "OK: $1"
  else FALLOS=$((FALLOS + 1)); echo "FALLO: $1 — esperado «$2», obtenido «$3»" >&2; fi
}
# job TEXTO ID -> el job entero, sin comentarios
job() { awk -v id="  $2:" '$0 == id {d=1; print; next} d && /^  [a-z0-9-]+:$/ {exit} d' <<< "$1" | grep -vE '^ *#'; }
cuenta() { grep -cE -- "$2" <<< "$1" || true; }
literal() { grep -cF -- "$2" <<< "$1" || true; }

for par in "ci.yml|$TEXTO_CI" "seguridad-codigo.yml|$TEXTO_SEG"; do
  nombre="${par%%|*}"; texto="${par#*|}"
  igual "$nombre corre al salir de borrador y conserva los tipos de por defecto" 1 "$(grep -cxF '    types: [opened, synchronize, reopened, ready_for_review]' <<< "$texto" || true)"
  igual "$nombre cancela el run anterior de la misma PR (el de borrador no sobrevive al de lista)" 1 "$(grep -cxF "  cancel-in-progress: \${{ github.event_name == 'pull_request' }}" <<< "$texto" || true)"
done

echo "=== Lo caro no corre en borrador ==="
for id in compilacion-compartida compilacion-y-unitarios formato; do
  igual "$id no corre en borrador" 1 "$(cuenta "$(job "$TEXTO_CI" "$id")" '^    if: .*github\.event\.pull_request\.draft != true')"
done
for id in tests-integracion e2e-bloques load-test; do
  igual "$id exige la compilación compartida en verde" 1 "$(cuenta "$(job "$TEXTO_CI" "$id")" "^    if: \\$\\{\\{ !cancelled\\(\\) && needs\\.compilacion-compartida\\.result == 'success' && ")"
done
igual "la matriz de CodeQL no corre en borrador" 1 "$(grep -cxF '      github.event.pull_request.draft != true &&' <<< "$(job "$TEXTO_SEG" codeql)" || true)"
for id in sbom zap-baseline; do
  igual "$id no corre en borrador" 1 "$(grep -cxF "    if: github.event_name != 'merge_group' && github.event.pull_request.draft != true" <<< "$(job "$TEXTO_SEG" "$id")" || true)"
done

echo "=== Los obligatorios que no corren salen en rojo, no saltados ==="
# rojo_en_borrador ID PASOS_ANTES: el paso rojo, entero, y cuántos pasos van delante
rojo_en_borrador() {
  local texto paso antes
  texto="$(job "$TEXTO_CI" "$1")"
  paso="$(grep -xFA4 -- '      - name: En borrador no se prueba (rojo a propósito)' <<< "$texto" || true)"
  igual "$1: el paso corre solo en borrador" 1 "$(grep -cxF '        if: github.event.pull_request.draft == true' <<< "$paso" || true)"
  igual "$1: el paso termina en error" "          exit 1" "$(sed -n '5p' <<< "$paso")"
  antes="$(sed '/En borrador no se prueba/,$d' <<< "$texto" | grep -cE '^      - ' || true)"
  igual "$1: pasos por delante del rojo" "$2" "$antes"
  igual "$1: ningún paso ni el job se toleran en rojo antes de él" 0 "$(sed '/En borrador no se prueba/,$d' <<< "$texto" | grep -c 'continue-on-error' || true)"
}
rojo_en_borrador docker-build 0
rojo_en_borrador deploy-script-tests 0
rojo_en_borrador migraciones-pendientes 2
igual "«Build, format y tests» recibe si la PR es un borrador" 1 "$(grep -cxF '          BORRADOR: ${{ github.event.pull_request.draft == true }}' <<< "$(job "$TEXTO_CI" build-and-test)" || true)"
igual "«Tests E2E (Playwright)» recibe si la PR es un borrador" 1 "$(grep -cxF '          BORRADOR: ${{ github.event.pull_request.draft == true }}' <<< "$(job "$TEXTO_CI" e2e-tests)" || true)"
igual "«CodeQL (resultado)» recibe si la PR es un borrador" 1 "$(grep -cxF '          BORRADOR: ${{ github.event.pull_request.draft == true }}' <<< "$(job "$TEXTO_SEG" codeql-resultado)" || true)"

# Leen la cobertura, que en borrador no existe: sin la condición, cada push a un
# borrador deja anotaciones de error que no dicen nada. Solo ellos la llevan: en un
# paso que decide el resultado, taparía el rojo.
for paso in "Informe de cobertura" "Informe de cobertura por capas y por zona de riesgo (REC-210)" "Publicar el informe de cobertura por capas"; do
  igual "«$paso» no corre en borrador" "        if: always() && github.event.pull_request.draft != true" "$(grep -xFA1 -- "      - name: $paso" <<< "$(job "$TEXTO_CI" build-and-test)" | sed -n '2p')"
done
igual "«Build, format y tests» no salta ningún otro paso en borrador" 3 "$(literal "$(job "$TEXTO_CI" build-and-test)" 'pull_request.draft != true')"

echo "=== Ningún obligatorio puede saltarse ==="
# Los ocho de la regla de main (2026-12-24). Si uno pasa a tener `if:` o `needs:`
# a nivel de job sin `always()`, puede quedar saltado, que GitHub da por bueno.
obligatorio() {
  local texto; texto="$(job "$1" "$2")"
  igual "$2 es «$3»" 1 "$(grep -cxF "    name: $3" <<< "$texto" || true)"
  if [[ "$4" == siempre ]]; then
    igual "$2 corre siempre, aunque falle lo anterior" 1 "$(cuenta "$texto" '^    if: (always\(\)|\$\{\{ always\(\) \}\})$')"
  else
    igual "$2 no tiene condición ni dependencias" 0 "$(cuenta "$texto" '^    ["'\'']?(if|needs)["'\'']? *:')"
    # Un paso saltado en borrador dejaría el check en verde sin haber mirado nada.
    igual "$2 no salta ningún paso en borrador" 0 "$(literal "$texto" 'pull_request.draft != true')"
  fi
}
obligatorio "$TEXTO_CI" build-and-test "Build, format y tests" siempre
obligatorio "$TEXTO_CI" migraciones-pendientes "Detectar migraciones EF olvidadas" libre
obligatorio "$TEXTO_CI" docker-build "Build de la imagen de despliegue" libre
obligatorio "$TEXTO_CI" gitleaks "Escaneo de secretos (gitleaks)" libre
obligatorio "$TEXTO_CI" deploy-script-tests "Prueba de mutación — SHA determinista en el despliegue" libre
obligatorio "$TEXTO_CI" licencias-dependencias "Licencias de dependencias" libre
obligatorio "$TEXTO_CI" paquetes-vulnerables "Paquetes NuGet vulnerables" libre
obligatorio "$TEXTO_SEG" codeql-resultado "CodeQL (resultado)" siempre

# paso TEXTO ID NOMBRE -> el paso entero, sin comentarios ni líneas en blanco
paso() { job "$1" "$2" | awk -v n="      - name: $3" '$0 == n {d=1; print; next} d && /^      - / {exit} d && NF'; }
# El paso que decide cada agregador, con todas sus claves: un `if:` o cualquier otra
# que se le añada cambia la lista. La última línea también se fija, porque en YAML una
# más sangrada seguiría la orden. Sus `env` los fija ci-exigir-dependencias.tests.sh.
# decide TEXTO ID PASO CLAVES ÚLTIMA_LÍNEA
decide() {
  local entero; entero="$(paso "$1" "$2" "$3")"
  igual "$2: el paso que decide no lleva más claves que las suyas" "$4" "$(grep -E '^        [^ ]' <<< "$entero" | sed -E 's/^ +([^:]*):.*/\1/' | paste -sd' ' -)"
  igual "$2: el paso que decide acaba donde debe" "$5" "$(tail -n 1 <<< "$entero")"
}
decide "$TEXTO_CI" build-and-test "Exigir que las dependencias hayan pasado" "id env run" "        run: bash scripts/ci-exigir-dependencias.sh"
decide "$TEXTO_CI" e2e-tests "Exigir que los bloques de E2E terminaron como deben" "id env run" "        run: bash scripts/ci-exigir-dependencias.sh"
decide "$TEXTO_SEG" codeql-resultado "Comprobar zizmor y la matriz de CodeQL" "env run" "          exit 1"
# La imagen tolera sus dos builds: este paso convierte el doble fallo en rojo. Entero,
# salvo el texto del error.
igual "docker-build: el doble fallo del build es rojo" "      - name: Fallar si los dos intentos del build fallaron
        if: steps.construir-imagen.outcome == 'failure' && steps.construir-imagen-reintento.outcome != 'success'
        run: |
          echo
          exit 1" "$(paso "$TEXTO_CI" docker-build "Fallar si los dos intentos del build fallaron" | sed -E 's/^( +echo) "::error::[^"$`]*"$/\1/')"

echo "=== Ningún rojo se tolera ni se salta fuera de lo previsto ==="
# Los agregadores solo leen el resultado de otros jobs: un paso tolerado o saltado allí
# les llega como `success`. Por eso el inventario es de los workflows enteros, y no solo
# de los ocho obligatorios. Un caso nuevo se añade aquí a propósito.
# marcados TEXTO REGEX -> «job|paso» de cada línea que casa; el paso es «-» a nivel de job
marcados() {
  grep -vE '^ *#' <<< "$1" | awk -v r="$2" '
    /^  [A-Za-z0-9_-]+:/ {j=$1; sub(/:.*/, "", j); p="-"}
    /^ +- / && /^(    |      )- / {p=$0; sub(/^ +- (name: )?/, "", p)}
    $0 ~ r {print j "|" p}'
}
# En cualquier posición de la línea, para ver también la forma en flujo y la entrecomillada.
# Se descuenta el único texto que solo lo nombra.
TOLERA='continue-on-error'
igual "ci.yml: solo se toleran en rojo los pasos previstos" "tests-integracion|Descargar compilación compartida
compilacion-y-unitarios|Informe de cobertura de la Web
build-and-test|Informe de cobertura
build-and-test|Informe de cobertura por capas y por zona de riesgo (REC-210)
docker-build|Construir imagen Docker
docker-build|Construir imagen Docker (segundo intento, espejo de reserva)
e2e-bloques|Descargar compilación compartida
load-test|-
load-test|Descargar compilación compartida" "$(marcados "$(sed 's/: su continue-on-error no los marca en rojo\."$//' <<< "$TEXTO_CI")" "$TOLERA")"
igual "seguridad-codigo.yml: ningún rojo se tolera" "" "$(marcados "$TEXTO_SEG" "$TOLERA")"

# condiciones TEXTO ID -> «paso|condición» de cada paso con `if:`
condiciones() {
  job "$1" "$2" | awk '
    /^      - / {p=$0; sub(/^      - (name: )?/, "", p)}
    /^    steps:/ {s=1}
    s && /^ *(- )?["\047]?if["\047]? *:|[{,] *["\047]?if["\047]? *:/ {c=$0; sub(/^ *(- )?["\047]?if["\047]? *: */, "", c); print p "|" c}'
}
ROJO_BORRADOR="En borrador no se prueba (rojo a propósito)|github.event.pull_request.draft == true"
EN_PR="github.event_name == 'pull_request' || github.event_name == 'merge_group'"
for id in formato borde-caddy gitleaks licencias-dependencias paquetes-vulnerables; do
  igual "$id: ningún paso es condicional" "" "$(condiciones "$TEXTO_CI" "$id")"
done
for id in zizmor codeql codeql-resultado; do
  igual "$id: ningún paso es condicional" "" "$(condiciones "$TEXTO_SEG" "$id")"
done
igual "deploy-script-tests: pasos condicionales" "$ROJO_BORRADOR" "$(condiciones "$TEXTO_CI" deploy-script-tests)"
igual "migraciones-pendientes: pasos condicionales" "Comprobar el orden de las migraciones (temprano)|$EN_PR
$ROJO_BORRADOR" "$(condiciones "$TEXTO_CI" migraciones-pendientes)"
igual "extension-arneses: pasos condicionales" "Traer la extensión de la rama base|$EN_PR" "$(condiciones "$TEXTO_CI" extension-arneses)"
igual "compilacion-y-unitarios: pasos condicionales" "Tests de componentes Blazor|\${{ !cancelled() && steps.compilar.outcome == 'success' }}
Publicar la secuencia de blame si los tests fallaron o se cortaron|failure() || cancelled()
Informe de cobertura de la Web|always()" "$(condiciones "$TEXTO_CI" compilacion-y-unitarios)"
igual "tests-integracion: pasos condicionales" "Descargar compilación compartida (segundo intento)|steps.descargar-compilacion.outcome != 'success'
Guardar el log de PostgreSQL de este bloque|failure()
Diagnosticar el log de PostgreSQL si el bloque fallo|failure()
Publicar el log de PostgreSQL del bloque|failure()
Publicar los resultados del bloque si falló o se cortó|failure() || cancelled()" "$(condiciones "$TEXTO_CI" tests-integracion)"

echo "=== Fuera de una PR en borrador, nada cambia ==="
# En un push `github.event.pull_request` no existe: la expresión vale null, y
# null no es igual a `true`, así que todo corre. Se fija una sola forma de
# escribirla para que la regla se compruebe de un vistazo.
for par in "ci.yml|$TEXTO_CI" "seguridad-codigo.yml|$TEXTO_SEG"; do
  usos="$(grep -vE '^ *#' <<< "${par#*|}" | grep -F 'pull_request.draft' || true)"
  igual "${par%%|*}: toda condición de borrador compara con true" 0 "$(grep -cvE 'github\.event\.pull_request\.draft (==|!=) true' <<< "$usos" || true)"
done

echo
echo "Pruebas: $PRUEBAS · Fallos: $FALLOS"
(( FALLOS == 0 )) || exit 1
