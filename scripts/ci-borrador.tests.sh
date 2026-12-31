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
job() { awk -v id="  $2:" '$0 == id {d=1; print; next} d && /^  [A-Za-z0-9_"\047-]+ *:/ {exit} d' <<< "$1" | grep -vE '^ *#'; }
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
OBLIGATORIOS_CI=()
OBLIGATORIOS_SEG=()
obligatorio() {
  local texto; texto="$(job "$1" "$2")"
  if [[ "$1" == "$TEXTO_CI" ]]; then OBLIGATORIOS_CI+=("$2"); else OBLIGATORIOS_SEG+=("$2"); fi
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
# El paso que decide cada agregador, entero: cualquier clave, variable o línea que se
# añada, falte o cambie en uno de los dos falla aquí.
igual "build-and-test: el paso «Exigir…» es el previsto" "      - name: Exigir que las dependencias hayan pasado
        id: exigir
        env:
          EVENTO: \${{ github.event_name }}
          BORRADOR: \${{ github.event.pull_request.draft == true }}
          R_COMPILACION: \${{ needs.compilacion-y-unitarios.result }}
          R_FORMATO: \${{ needs.formato.result }}
          R_EXTENSION: \${{ needs.extension-arneses.result }}
          R_BORDE: \${{ needs.borde-caddy.result }}
          R_INTEGRACION: \${{ needs.tests-integracion.result }}
          R_E2E: \${{ needs.e2e-tests.result }}
          R_ALCANCE: \${{ needs.alcance.result }}
          ALCANCE_INTEGRACION: \${{ needs.alcance.outputs.integracion }}
          ALCANCE_E2E: \${{ needs.alcance.outputs.e2e }}
        run: bash scripts/ci-exigir-dependencias.sh" "$(paso "$TEXTO_CI" build-and-test "Exigir que las dependencias hayan pasado")"
igual "e2e-tests: el paso «Exigir…» es el previsto" "      - name: Exigir que los bloques de E2E terminaron como deben
        id: exigir
        env:
          SOLO_E2E: \"1\"
          EVENTO: \${{ github.event_name }}
          BORRADOR: \${{ github.event.pull_request.draft == true }}
          R_E2E: \${{ needs.e2e-bloques.result }}
          R_ALCANCE: \${{ needs.alcance.result }}
          ALCANCE_E2E: \${{ needs.alcance.outputs.e2e }}
        run: bash scripts/ci-exigir-dependencias.sh" "$(paso "$TEXTO_CI" e2e-tests "Exigir que los bloques de E2E terminaron como deben")"
# El guion de este lo ejecuta codeql-resultado.tests.sh, que también fija su `env`.
igual "codeql-resultado: el paso que decide no lleva más claves que las suyas" "env run" "$(paso "$TEXTO_SEG" codeql-resultado "Comprobar zizmor y la matriz de CodeQL" | grep -E '^        [^ ]' | sed -E 's/^ +([^:]*):.*/\1/' | paste -sd' ' -)"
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
    /^    [A-Za-z"\047]/ {p="-"}
    /^(    |      )- / {p=$0; sub(/^ +- (name: )?/, "", p)}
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
    /^    [A-Za-z"\047]/ {s=0}
    /^    ["\047]?steps["\047]? *:/ {s=1}
    /^(    |      )- / {p=$0; sub(/^ +- (name: )?/, "", p)}
    s && /^ *(- )?["\047]?if["\047]? *:|[{,] *["\047]?if["\047]? *:/ {c=$0; sub(/^ *(- )?["\047]?if["\047]? *: */, "", c); print p "|" c}'
}
# necesita TEXTO ID -> los ids de su `needs:`, uno por línea. Solo entiende la forma de
# una línea; con cualquier otra devuelve algo que no es un job, y la comparación falla.
necesita() {
  job "$1" "$2" | awk '
    /^    ["\047]?needs["\047]? *:/ {
      v=$0; sub(/^[^:]*: */, "", v); sub(/ +#.*$/, "", v); gsub(/[][,"\047]/, " ", v)
      n=split(v, a, " "); if (n == 0) print "(needs-en-varias-lineas)"
      for (i=1; i<=n; i++) print a[i]
    }'
}
# inventario TEXTO ID… -> esos jobs y, por `needs`, todos los que los alimentan: cada uno
# con sus pasos condicionales. La lista no se escribe a mano, así que un job nuevo que
# alimente a un obligatorio sale aquí y falla hasta que se declara.
inventario() {
  local texto="$1" id pendientes vistos=""; shift; pendientes="$(printf '%s\n' "$@")"
  while [[ -n "$pendientes" ]]; do
    id="${pendientes%%$'\n'*}"
    if [[ "$pendientes" == *$'\n'* ]]; then pendientes="${pendientes#*$'\n'}"; else pendientes=""; fi
    if [[ -z "$id" ]] || grep -qxF -- "$id" <<< "$vistos"; then continue; fi
    vistos+="$id"$'\n'
    pendientes+="${pendientes:+$'\n'}$(necesita "$texto" "$id")"
  done
  while IFS= read -r id; do
    [[ -z "$id" ]] && continue
    if [[ -n "$(job "$texto" "$id")" ]]; then echo "## $id"; else echo "## $id: no existe"; fi
    condiciones "$texto" "$id"
  done < <(LC_ALL=C sort <<< "$vistos")
}
igual "ci.yml: los pasos condicionales de los obligatorios y de lo que los alimenta son los previstos" "## alcance
## borde-caddy
## build-and-test
Comprobar el orden de las migraciones|github.event_name == 'pull_request' || github.event_name == 'merge_group'
Recoger el reparto de los bloques|steps.exigir.outputs.integracion != 'saltada'
Comprobar que los cuatro bloques descubrieron lo mismo|steps.exigir.outputs.integracion != 'saltada'
Comprobar que el reparto cubrio todas las clases|steps.exigir.outputs.integracion != 'saltada'
Recoger la cobertura de los bloques de integración|steps.exigir.outputs.integracion != 'saltada'
Comprobar que se ejecutaron todos los tests|steps.exigir.outputs.integracion != 'saltada'
Informe de cobertura|always() && github.event.pull_request.draft != true
Informe de cobertura por capas y por zona de riesgo (REC-210)|always() && github.event.pull_request.draft != true
Publicar el informe de cobertura por capas|always() && github.event.pull_request.draft != true
Umbral de cobertura del núcleo (ratchet)|steps.exigir.outputs.integracion != 'saltada'
Umbral de cobertura de la Web (ratchet)|always() && steps.exigir.outcome == 'success' && steps.recoger-cobertura-web.outcome == 'success'
Anotar el árbol probado|github.event_name == 'pull_request' && needs.alcance.outputs.integracion == 'true' && needs.alcance.outputs.e2e == 'true'
Publicar el árbol probado|steps.arbol-probado.outcome == 'success'
## compilacion-compartida
## compilacion-y-unitarios
Tests de componentes Blazor|\${{ !cancelled() && steps.compilar.outcome == 'success' }}
Publicar la secuencia de blame si los tests fallaron o se cortaron|failure() || cancelled()
Informe de cobertura de la Web|always()
## deploy-script-tests
En borrador no se prueba (rojo a propósito)|github.event.pull_request.draft == true
## docker-build
En borrador no se prueba (rojo a propósito)|github.event.pull_request.draft == true
Elegir el espejo de reserva para el segundo intento|steps.construir-imagen.outcome == 'failure'
Construir imagen Docker (segundo intento, espejo de reserva)|steps.construir-imagen.outcome == 'failure'
Fallar si los dos intentos del build fallaron|steps.construir-imagen.outcome == 'failure' && steps.construir-imagen-reintento.outcome != 'success'
Descargar la base de CVE del día|steps.cache-cve.outputs.cache-hit != 'true'
Guardar la base de CVE del día|steps.cache-cve.outputs.cache-hit != 'true'
## e2e-bloques
Descargar compilación compartida (segundo intento)|steps.descargar-compilacion.outcome != 'success'
Comprobar el directorio de logs si el E2E falla|failure()
Publicar logs de CaeManager.Web si el E2E falla|failure() || cancelled()
## e2e-tests
Recoger el reparto de los bloques de E2E|steps.exigir.outputs.e2e != 'saltada'
Comprobar que los cuatro bloques descubrieron lo mismo|steps.exigir.outputs.e2e != 'saltada'
Comprobar que el reparto cubrió todas las clases|steps.exigir.outputs.e2e != 'saltada'
Comprobar que se ejecutaron todos los tests de E2E|steps.exigir.outputs.e2e != 'saltada'
## extension-arneses
Traer la extensión de la rama base|github.event_name == 'pull_request' || github.event_name == 'merge_group'
## formato
## gitleaks
## licencias-dependencias
## migraciones-pendientes
Comprobar el orden de las migraciones (temprano)|github.event_name == 'pull_request' || github.event_name == 'merge_group'
En borrador no se prueba (rojo a propósito)|github.event.pull_request.draft == true
## paquetes-vulnerables
## tests-integracion
Comprobar la previa en un PostgreSQL desechable|matrix.bloque == 1
Comprobar los lectores de la previa en un PostgreSQL desechable|matrix.bloque == 1
Descargar compilación compartida (segundo intento)|steps.descargar-compilacion.outcome != 'success'
Guardar el log de PostgreSQL de este bloque|failure()
Diagnosticar el log de PostgreSQL si el bloque fallo|failure()
Publicar el log de PostgreSQL del bloque|failure()
Publicar los resultados del bloque si falló o se cortó|failure() || cancelled()" "$(inventario "$TEXTO_CI" "${OBLIGATORIOS_CI[@]}")"
igual "seguridad-codigo.yml: los pasos condicionales de los obligatorios y de lo que los alimenta son los previstos" "## codeql
## codeql-resultado
## zizmor" "$(inventario "$TEXTO_SEG" "${OBLIGATORIOS_SEG[@]}")"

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
