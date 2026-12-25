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

# Lo que CodeQL no analiza de C#: tres rutas, y en `src` solo código autogenerado.
RAIZ="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MIGRACIONES="src/CaeManager.Migrations.PostgreSQL/Migrations"
esperadas="  - \"$MIGRACIONES/*.Designer.cs\"
  - \"$MIGRACIONES/CaeManagerDbContextModelSnapshot.cs\"
  - \"tests/**\""
config="$(tr -d '\r' < "$RAIZ/.github/codeql/csharp.yml" | grep -vE '^ *(#|$)')"
if [[ "$config" == "name: CodeQL C#
paths-ignore:
$esperadas" ]]; then ok "CodeQL excluye de C# solo las tres rutas acordadas"
else fallo "la configuración de CodeQL para C# no es la acordada: $config"; fi
if [[ "$(tr -d '\r' < "$YML" | grep -cxF "          config-file: \${{ matrix.lenguaje == 'csharp' && './.github/codeql/csharp.yml' || '' }}")" -eq 1 ]]; then
  ok "la exclusión se aplica solo a C#"
else fallo "la exclusión se aplica solo a C#"; fi
# El job que analiza, entero y sin comentarios: la matriz, el checkout y los pasos
# también deciden qué se analiza. Solo la versión de las acciones puede cambiar.
esperado="$(cat <<'YAML'
  codeql:
    name: CodeQL (${{ matrix.lenguaje }})
    runs-on: ubuntu-latest
    timeout-minutes: 45
    if: >-
      vars.GHAS_DISPONIBLE == 'true' &&
      github.event.pull_request.draft != true &&
      (github.event_name != 'pull_request' ||
      (github.event.pull_request.head.repo.full_name == github.repository &&
       github.actor != 'dependabot[bot]'))
    permissions:
      contents: read
      actions: read
      security-events: write
    strategy:
      fail-fast: false
      matrix:
        lenguaje: [csharp, javascript-typescript, actions]
    steps:
      - uses: actions/checkout@SHA
        with:
          persist-credentials: false
      - name: Inicializar CodeQL
        uses: github/codeql-action/init@SHA
        with:
          languages: ${{ matrix.lenguaje }}
          build-mode: none
          queries: security-extended
          config-file: ${{ matrix.lenguaje == 'csharp' && './.github/codeql/csharp.yml' || '' }}
          dependency-caching: false
          trap-caching: false
      - name: Analizar
        env:
          RestoreForceEvaluate: "true"
        uses: github/codeql-action/analyze@SHA
        with:
          category: "/language:${{ matrix.lenguaje }}"
          upload: ${{ github.event_name == 'merge_group' && 'never' || 'always' }}
YAML
)"
real="$(tr -d '\r' < "$YML" | sed -n '/^  codeql:$/,/^  zizmor:$/p' | sed '$d' | grep -vE '^ *(#|$)' | sed -E 's/@[0-9a-f]{40} # v[^ ]+$/@SHA/')"
if [[ "$real" == "$esperado" ]]; then ok "el job que analiza es el acordado"
else fallo "el job que analiza no es el acordado:"; diff <(echo "$esperado") <(echo "$real") || true; fi
# Las variables del workflow también llegan al análisis. Se cuenta, sin `grep -q` al
# final de la tubería: con pipefail, el SIGPIPE daría un falso «no está».
variables="$(tr -d '\r' < "$YML" | sed -n '/^env:/,/^jobs:$/p' | grep -vE '^ *(#|$)')"
if [[ "$variables" == "env:
  DOTNET_NOLOGO: true
  DOTNET_CLI_TELEMETRY_OPTOUT: true
jobs:" && "$(tr -d '\r' < "$YML" | grep -vE '^ *#' | grep -cE 'CODEQL_|LGTM_')" -eq 0 ]]; then
  ok "ninguna variable cambia el análisis"
else fallo "ninguna variable cambia el análisis: $variables"; fi
# En Windows `python3` puede ser el acceso directo de la tienda.
PYTHON=python3; "$PYTHON" -c '' > /dev/null 2>&1 || PYTHON=python
if "$PYTHON" "$RAIZ/scripts/verificar-exclusion-codeql.tests.py"; then ok "la guarda rechaza código con lógica en lo excluido"
else fallo "la guarda rechaza código con lógica en lo excluido"; fi
if "$PYTHON" "$RAIZ/scripts/verificar-exclusion-codeql.py" "$RAIZ"; then ok "lo excluido no lleva lógica del producto"
else fallo "lo excluido no lleva lógica del producto"; fi

echo
echo "Pruebas: $PRUEBAS · Fallos: $FALLOS"
(( FALLOS == 0 )) || exit 1
