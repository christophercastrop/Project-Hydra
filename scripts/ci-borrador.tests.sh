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

echo "=== Ningún obligatorio puede saltarse ni tolerar un rojo ==="
# tolerados TEXTO_DEL_JOB -> los pasos con continue-on-error, en orden y separados por «|»
tolerados() {
  awk '/^      - /{p=$0; sub(/^      - (name: )?/, "", p)} /^    steps:/{s=1}
       /^ *(- )?["\047]?continue-on-error["\047]? *:/{l = l (l=="" ? "" : "|") (s ? p : "el job entero")} END{print l}' <<< "$1"
}
# Los ocho de la regla de main (2026-12-24). Si uno pasa a tener `if:` o `needs:`
# a nivel de job sin `always()`, puede quedar saltado, que GitHub da por bueno.
# obligatorio WORKFLOW ID NOMBRE siempre|libre [PASOS_TOLERADOS]
obligatorio() {
  local texto; texto="$(job "$1" "$2")"
  igual "$2 solo tolera en rojo los pasos previstos" "${5:-}" "$(tolerados "$texto")"
  igual "$2 es «$3»" 1 "$(grep -cxF "    name: $3" <<< "$texto" || true)"
  if [[ "$4" == siempre ]]; then
    igual "$2 corre siempre, aunque falle lo anterior" 1 "$(cuenta "$texto" '^    if: (always\(\)|\$\{\{ always\(\) \}\})$')"
  else
    igual "$2 no tiene condición ni dependencias" 0 "$(cuenta "$texto" '^    (if|needs):')"
    # Un paso saltado en borrador dejaría el check en verde sin haber mirado nada.
    igual "$2 no salta ningún paso en borrador" 0 "$(literal "$texto" 'pull_request.draft != true')"
  fi
}
obligatorio "$TEXTO_CI" build-and-test "Build, format y tests" siempre "Informe de cobertura|Informe de cobertura por capas y por zona de riesgo (REC-210)"
obligatorio "$TEXTO_CI" migraciones-pendientes "Detectar migraciones EF olvidadas" libre
obligatorio "$TEXTO_CI" docker-build "Build de la imagen de despliegue" libre "Construir imagen Docker|Construir imagen Docker (segundo intento, espejo de reserva)"
obligatorio "$TEXTO_CI" gitleaks "Escaneo de secretos (gitleaks)" libre
obligatorio "$TEXTO_CI" deploy-script-tests "Prueba de mutación — SHA determinista en el despliegue" libre
obligatorio "$TEXTO_CI" licencias-dependencias "Licencias de dependencias" libre
obligatorio "$TEXTO_CI" paquetes-vulnerables "Paquetes NuGet vulnerables" libre
obligatorio "$TEXTO_SEG" codeql-resultado "CodeQL (resultado)" siempre

# El paso que decide el resultado, con todas sus claves: un `if:` o cualquier otra
# que se le añada cambia la lista. La última línea también se fija, porque en YAML una
# más sangrada seguiría la orden.
# decide TEXTO ID PASO CLAVES ÚLTIMA_LÍNEA
decide() {
  local paso
  paso="$(job "$1" "$2" | awk -v n="      - name: $3" '$0 == n {d=1; print; next} d && /^      - / {exit} d && NF')"
  igual "$2: el paso que decide no lleva más claves que las suyas" "$4" "$(grep -E '^        [^ ]' <<< "$paso" | sed -E 's/^ +([^:]*):.*/\1/' | paste -sd' ' -)"
  igual "$2: el paso que decide acaba donde debe" "$5" "$(tail -n 1 <<< "$paso")"
}
decide "$TEXTO_CI" build-and-test "Exigir que las dependencias hayan pasado" "id env run" "        run: bash scripts/ci-exigir-dependencias.sh"
decide "$TEXTO_CI" e2e-tests "Exigir que los bloques de E2E terminaron como deben" "id env run" "        run: bash scripts/ci-exigir-dependencias.sh"
# La imagen tolera sus dos builds: este paso es el que convierte el doble fallo en rojo.
decide "$TEXTO_CI" docker-build "Fallar si los dos intentos del build fallaron" "if run" "          exit 1"
igual "docker-build: el doble fallo del build es rojo" 1 "$(grep -cxF "        if: steps.construir-imagen.outcome == 'failure' && steps.construir-imagen-reintento.outcome != 'success'" <<< "$(job "$TEXTO_CI" docker-build)" || true)"
decide "$TEXTO_SEG" codeql-resultado "Comprobar zizmor y la matriz de CodeQL" "env run" "          exit 1"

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
