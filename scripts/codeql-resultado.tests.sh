#!/bin/bash
# Prueba de «CodeQL (resultado)», el check obligatorio de seguridad-codigo.yml.
#
# Ese job no hace checkout (no ejecuta código del repositorio), así que su guion
# vive en el workflow. Aquí se extrae tal cual y se ejecuta con cada combinación
# de resultados. Del 2026-11-30 al 2026-12-24 el check salió en verde sin que
# CodeQL corriera: lo que fija esta prueba es que eso no vuelva a pasar.
set -uo pipefail

YML="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/.github/workflows/seguridad-codigo.yml"
PRUEBAS=0
FALLOS=0
ok() { PRUEBAS=$((PRUEBAS + 1)); echo "OK: $1"; }
fallo() { PRUEBAS=$((PRUEBAS + 1)); FALLOS=$((FALLOS + 1)); echo "FALLO: $1" >&2; }

job="$(tr -d '\r' < "$YML" | sed -n '/^  codeql-resultado:$/,/^  sbom:$/p')"
guion="$(sed -n '/^        run: |$/,/^  sbom:$/p' <<< "$job" | sed -n 's/^          //p')"
if [[ "$guion" != *'$RESULTADO'* || "$guion" != *'$ZIZMOR'* ]]; then
  echo "FALLO: no se pudo extraer el guion de «CodeQL (resultado)»." >&2
  exit 1
fi

# caso ESPERADO ZIZMOR CODEQL SIN_PERMISO [BORRADOR]
caso() {
  local salida estado=0
  salida="$(ZIZMOR="$2" RESULTADO="$3" SIN_PERMISO_DE_SUBIDA="$4" BORRADOR="${5:-false}" GITHUB_STEP_SUMMARY=/dev/null bash -e -c "$guion" 2>&1)" || estado=$?
  local obtenido=verde
  [[ "$estado" -eq 0 ]] || obtenido=rojo
  if [[ "$obtenido" == "$1" ]]; then ok "zizmor=$2 codeql=$3 sin_permiso=$4 borrador=${5:-false} -> $1"
  else fallo "zizmor=$2 codeql=$3 sin_permiso=$4 borrador=${5:-false}: esperado $1, obtenido $obtenido ($salida)"; fi
}

for ajena in true false ""; do
  caso verde success success "$ajena"
  for r in failure cancelled ""; do caso rojo success "$r" "$ajena"; done
  for z in failure cancelled skipped ""; do
    for r in success skipped; do caso rojo "$z" "$r" "$ajena"; done
  done
done
caso verde success skipped true
caso rojo success skipped false
caso rojo success skipped ""
# En borrador, rojo siempre: también en la PR de un fork o de Dependabot.
for r in success skipped failure cancelled; do
  for ajena in true false; do caso rojo success "$r" "$ajena" true; done
done

contiene() {
  if [[ "$(grep -cxF -- "$2" <<< "$job")" -eq 1 ]]; then ok "$1"; else fallo "$1"; fi
}
contiene "el check conserva su nombre" "    name: CodeQL (resultado)"
contiene "un run cancelado publica un rojo, no un salto" '    if: ${{ always() }}'
contiene "depende de la matriz y de zizmor" "    needs: [codeql, zizmor]"
contiene "lee el resultado de la matriz" '          RESULTADO: ${{ needs.codeql.result }}'
contiene "lee el resultado de zizmor" '          ZIZMOR: ${{ needs.zizmor.result }}'
contiene "sabe si la PR es un borrador" '          BORRADOR: ${{ github.event.pull_request.draft == true }}'
contiene "solo un fork o Dependabot pueden saltarse CodeQL" "          SIN_PERMISO_DE_SUBIDA: \${{ github.event_name == 'pull_request' && (github.event.pull_request.head.repo.full_name != github.repository || github.actor == 'dependabot[bot]') }}"

echo
echo "Pruebas: $PRUEBAS · Fallos: $FALLOS"
(( FALLOS == 0 )) || exit 1
