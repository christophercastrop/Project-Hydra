#!/bin/bash
# Tests de scripts/ci-alcance.sh con un `gh` simulado.
#
# El `gh` falso se antepone al PATH en un directorio temporal y contesta por
# endpoint con el contenido de un fichero de fixture, ya en la forma final
# (post --jq) que produce el `gh` real, que es lo único que el guion consume:
#   runs   -> .../actions/workflows/ci.yml/runs?...   (seis campos separados por |)
#   labels -> .../issues/N/labels                      (un nombre por línea)
#   files  -> .../pulls/N/files                        (una ruta por línea)
# Un fichero cuya primera línea sea MOCK_ERROR simula que `gh` falla. Si falta
# el fichero, el `gh` falso también falla: una llamada no prevista nunca
# devuelve «vacío» por accidente.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="$SCRIPT_DIR/ci-alcance.sh"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

mkdir -p "$TMP/bin"
cat > "$TMP/bin/gh" <<'MOCK'
#!/bin/bash
todo="$*"
echo "$todo" >> "$FIXTURE_DIR/llamadas.log"
case "$todo" in
  *"/actions/workflows/ci.yml/runs?"*) f="$FIXTURE_DIR/runs" ;;
  *"/actions/artifacts?name="*)        f="$FIXTURE_DIR/artefactos" ;;
  *"/actions/runs/"*)                  id="${todo#*/actions/runs/}"; f="$FIXTURE_DIR/run-${id%% *}" ;;
  *"/issues/"*"/labels"*)              f="$FIXTURE_DIR/labels" ;;
  *"/pulls/"*"/files"*)                f="$FIXTURE_DIR/files" ;;
  *) echo "MOCK gh: llamada no prevista: $todo" >&2; exit 1 ;;
esac
[[ -f "$f" ]] || { echo "MOCK gh: sin fixture para $todo" >&2; exit 1; }
[[ "$(head -n1 "$f")" == "MOCK_ERROR" ]] && { echo "MOCK gh: fallo simulado" >&2; exit 1; }
cat "$f"
MOCK
chmod +x "$TMP/bin/gh"
# `git` simulado: solo contesta a las dos preguntas que hace el guion.
cat > "$TMP/bin/git" <<'MOCK'
#!/bin/bash
case "$*" in
  "rev-parse HEAD")          echo "${GIT_CABEZA:-}" ;;
  "rev-parse HEAD^{tree}")   echo "${GIT_ARBOL:-}" ;;
  *) echo "MOCK git: llamada no prevista: $*" >&2; exit 1 ;;
esac
[[ "${GIT_FALLA:-}" != "1" ]]
MOCK
chmod +x "$TMP/bin/git"

REPO="Owner/repo-de-prueba"
SHA="1111111111111111111111111111111111111111"
OTRO="2222222222222222222222222222222222222222"
RUTA=".github/workflows/ci.yml"
ARBOL="3333333333333333333333333333333333333333"
PRUEBAS=0
FALLOS=0

nuevo() { FIXTURE_DIR="$(mktemp -d "$TMP/fx.XXXXXX")"; }
fx() { local n="$1"; shift; printf '%s\n' "$@" > "$FIXTURE_DIR/$n"; }
fx_vacia() { : > "$FIXTURE_DIR/$1"; }
run_tsv() { printf '%s|%s|%s|%s|%s|%s' "$@"; }

# correr EVENTO [PR]  -> CODIGO y RES="integracion e2e carga" leído de GITHUB_OUTPUT
correr() {
  : > "$FIXTURE_DIR/out"
  # COLA_ENV sin definir = hay cola (el caso de las pruebas de pull_request de
  # abajo); COLA_ENV="" o cualquier otro valor = sin cola.
  FIXTURE_DIR="$FIXTURE_DIR" PATH="$TMP/bin:$PATH" EVENTO="$1" PR_NUMERO="${2:-}" CI_ALCANCE_ESPERA_PUSH_S=0 \
    COLA_DE_FUSION="${COLA_ENV-true}" GIT_CABEZA="${CABEZA_ENV-$SHA}" GIT_ARBOL="${ARBOL_ENV-$ARBOL}" \
    GITHUB_REPOSITORY="${REPO_ENV-$REPO}" GITHUB_SHA="${SHA_ENV-$SHA}" GITHUB_OUTPUT="$FIXTURE_DIR/out" \
    bash "$SCRIPT" > "$FIXTURE_DIR/stdout" 2> "$FIXTURE_DIR/stderr"
  CODIGO=$?
  local i e c
  i="$(sed -n 's/^integracion=//p' "$FIXTURE_DIR/out" | tail -1)"
  e="$(sed -n 's/^e2e=//p' "$FIXTURE_DIR/out" | tail -1)"
  c="$(sed -n 's/^carga=//p' "$FIXTURE_DIR/out" | tail -1)"
  RES="$i $e $c"
}

assert() {
  local desc="$1" esp="$2"
  PRUEBAS=$((PRUEBAS + 1))
  if [[ "$CODIGO" == 0 && "$RES" == "$esp" ]]; then
    echo "OK: $desc -> $esp"
  else
    FALLOS=$((FALLOS + 1))
    echo "FALLO: $desc — esperado '$esp', obtenido '$RES' (código $CODIGO)" >&2
    sed 's/^/  /' "$FIXTURE_DIR/stdout" "$FIXTURE_DIR/stderr" >&2
  fi
}

TODO="true true true"
NADA="false false false"

echo "=== merge_group y eventos no previstos: todo, sin llamar a gh ==="
nuevo; correr merge_group; assert "grupo de fusión" "$TODO"
PRUEBAS=$((PRUEBAS + 1))
if [[ -f "$FIXTURE_DIR/llamadas.log" ]]; then FALLOS=$((FALLOS + 1)); echo "FALLO: merge_group llamó a gh" >&2; else echo "OK: merge_group no consulta nada"; fi
nuevo; correr workflow_dispatch; assert "evento no previsto" "$TODO"
nuevo; correr ""; assert "evento vacío" "$TODO"

echo "=== push ==="
nuevo; fx runs "$(run_tsv "$SHA" merge_group success "$RUTA" "$REPO" "$REPO")"
correr push; assert "push con run del grupo en verde para el mismo SHA" "$NADA"
PRUEBAS=$((PRUEBAS + 1))
if grep -q "head_sha=$SHA" "$FIXTURE_DIR/llamadas.log" && grep -q "event=merge_group" "$FIXTURE_DIR/llamadas.log" && grep -q "status=success" "$FIXTURE_DIR/llamadas.log" && grep -q "/actions/workflows/ci.yml/runs" "$FIXTURE_DIR/llamadas.log"; then
  echo "OK: la consulta acota por workflow ci.yml, SHA, evento y estado"
else
  FALLOS=$((FALLOS + 1)); echo "FALLO: la consulta no acota por workflow, SHA, evento y estado" >&2
fi
PRUEBAS=$((PRUEBAS + 1))
if [[ "$(wc -l < "$FIXTURE_DIR/llamadas.log")" -eq 1 ]]; then echo "OK: con el run a la primera no se reintenta"; else FALLOS=$((FALLOS + 1)); echo "FALLO: se reintentó sin necesidad" >&2; fi

nuevo; fx_vacia runs
correr push; assert "push: la API no devuelve ningún run (push directo)" "$TODO"
PRUEBAS=$((PRUEBAS + 1))
if [[ "$(wc -l < "$FIXTURE_DIR/llamadas.log")" -eq 3 ]]; then echo "OK: sin run, pregunta tres veces antes de rendirse"; else FALLOS=$((FALLOS + 1)); echo "FALLO: no preguntó tres veces" >&2; fi
nuevo; fx runs MOCK_ERROR
correr push; assert "push: gh falla" "$TODO"
nuevo; fx runs "$(run_tsv "$OTRO" merge_group success "$RUTA" "$REPO" "$REPO")"
correr push; assert "push: run verde del grupo, pero de OTRO SHA" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" pull_request success "$RUTA" "$REPO" "$REPO")"
correr push; assert "push: run verde del mismo SHA, pero de pull_request" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" push success "$RUTA" "$REPO" "$REPO")"
correr push; assert "push: run verde del mismo SHA, pero de push" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group failure "$RUTA" "$REPO" "$REPO")"
correr push; assert "push: run del grupo en rojo" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group cancelled "$RUTA" "$REPO" "$REPO")"
correr push; assert "push: run del grupo cancelado" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group "" "$RUTA" "$REPO" "$REPO")"
correr push; assert "push: run del grupo sin conclusión (en curso)" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group success ".github/workflows/otro.yml" "$REPO" "$REPO")"
correr push; assert "push: run verde de OTRO workflow" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group success "$RUTA" "Otro/repo" "$REPO")"
correr push; assert "push: run de otro repositorio" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group success "$RUTA" "$REPO" "Fork/repo-de-prueba")"
correr push; assert "push: run cuya cabeza viene de un fork" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group success "$RUTA" "$REPO" "")"
correr push; assert "push: run sin repositorio de cabeza" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group success "" "$REPO" "$REPO")"
correr push; assert "push: run sin ruta de workflow" "$TODO"
nuevo; fx runs "basura sin separadores"
correr push; assert "push: respuesta con forma inesperada" "$TODO"
nuevo; fx runs "$(run_tsv "$OTRO" merge_group success "$RUTA" "$REPO" "$REPO")" "$(run_tsv "$SHA" merge_group success "$RUTA" "$REPO" "$REPO")"
correr push; assert "push: varios runs, el segundo es el bueno" "$NADA"
nuevo; fx runs "$(run_tsv "$SHA" merge_group success "$RUTA" "$REPO" "$REPO")"
SHA_ENV="" correr push; assert "push: sin SHA en el entorno" "$TODO"
nuevo; fx runs "$(run_tsv "$SHA" merge_group success "$RUTA" "$REPO" "$REPO")"
REPO_ENV="" correr push; assert "push: sin repositorio en el entorno" "$TODO"

echo "=== push sin cola de fusión: ¿una PR ya probó este mismo árbol? ==="
SOLO_K6="false false true"
AHORA="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
# artefacto NOMBRE RUN REPO REPO_CABEZA [CADUCADO]
artefacto() { printf '%s|%s|%s|%s|%s' "$1" "${5-false}" "$2" "$3" "$4"; }
run_pr() { printf '%s|%s|%s|%s|%s|%s|%s' "${CREADO-$AHORA}" "$@"; }
BUENO="$(artefacto "arbol-probado-$ARBOL" 501 9 9)"
RUN_BUENO="$(run_pr pull_request completed success "$RUTA" "$REPO" "$REPO")"
pushsc() { COLA_ENV="" GITHUB_RUN_ATTEMPT="${INTENTO-1}" correr push; }

nuevo; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; pushsc
assert "mismo árbol probado por una PR en verde: solo k6" "$SOLO_K6"
PRUEBAS=$((PRUEBAS + 1))
if grep -q "artifacts?name=arbol-probado-$ARBOL&" "$FIXTURE_DIR/llamadas.log"; then echo "OK: pregunta por el árbol de este commit"; else FALLOS=$((FALLOS + 1)); echo "FALLO: no preguntó por el árbol de este commit" >&2; fi
for intento in 2 ""; do
  nuevo; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; INTENTO="$intento" pushsc
  assert "rerun de main, o intento desconocido ('$intento')" "$TODO"
done
nuevo; fx_vacia artefactos; pushsc
assert "main avanzó o push directo: nadie probó este árbol" "$TODO"
nuevo; fx artefactos MOCK_ERROR; pushsc
assert "no se pueden leer los artefactos" "$TODO"
nuevo; fx artefactos "$BUENO"; pushsc
assert "no se puede leer el run del artefacto" "$TODO"
nuevo; fx artefactos "$(artefacto "arbol-probado-$OTRO" 501 9 9)"; fx run-501 "$RUN_BUENO"; pushsc
assert "artefacto de otro árbol" "$TODO"
nuevo; fx artefactos "$(artefacto "arbol-probado-$ARBOL" 501 9 7)"; fx run-501 "$RUN_BUENO"; pushsc
assert "artefacto publicado desde un fork" "$TODO"
nuevo; fx artefactos "$(artefacto "arbol-probado-$ARBOL" 501 "" "")"; fx run-501 "$RUN_BUENO"; pushsc
assert "artefacto sin repositorio" "$TODO"
nuevo; fx artefactos "$(artefacto "arbol-probado-$ARBOL" "" 9 9)"; pushsc
assert "artefacto sin run" "$TODO"
for caducado in true ""; do
  nuevo; fx artefactos "$(artefacto "arbol-probado-$ARBOL" 501 9 9 "$caducado")"; fx run-501 "$RUN_BUENO"; pushsc
  assert "artefacto caducado o sin ese dato ('$caducado')" "$TODO"
done
for creado in "" "no es una fecha" "$(date -u -d '73 hours ago' +%Y-%m-%dT%H:%M:%SZ)"; do
  nuevo; fx artefactos "$BUENO"; fx run-501 "$(CREADO="$creado" run_pr pull_request completed success "$RUTA" "$REPO" "$REPO")"; pushsc
  assert "run viejo o sin fecha ('$creado')" "$TODO"
done
nuevo; fx artefactos "$BUENO"; fx run-501 "$(CREADO="$(date -u -d '71 hours ago' +%Y-%m-%dT%H:%M:%SZ)" run_pr pull_request completed success "$RUTA" "$REPO" "$REPO")"; pushsc
assert "run de hace 71 horas" "$SOLO_K6"
# El `gh` falso devuelve la respuesta ya filtrada: aquí se fija el texto de los dos filtros.
for filtro in "[.name, (.expired | tostring), .workflow_run.id, .workflow_run.repository_id, .workflow_run.head_repository_id]" \
              "[.created_at, .event, .status, .conclusion, .path, .repository.full_name, .head_repository.full_name]"; do
  PRUEBAS=$((PRUEBAS + 1))
  if grep -qF -- "$filtro" "$SCRIPT"; then echo "OK: filtro $filtro"; else FALLOS=$((FALLOS + 1)); echo "FALLO: falta el filtro $filtro" >&2; fi
done
nuevo; fx artefactos "basura sin separadores"; pushsc
assert "respuesta con forma inesperada" "$TODO"
for caso in "push completed success $RUTA $REPO $REPO" "pull_request completed failure $RUTA $REPO $REPO" \
            "pull_request completed cancelled $RUTA $REPO $REPO" "pull_request in_progress success $RUTA $REPO $REPO" \
            "pull_request completed success .github/workflows/otro.yml $REPO $REPO" \
            "pull_request completed success $RUTA Otro/repo $REPO" "pull_request completed success $RUTA $REPO Fork/repo-de-prueba"; do
  read -r -a campos <<< "$caso"
  nuevo; fx artefactos "$BUENO"; fx run-501 "$(run_pr "${campos[@]}")"; pushsc
  assert "run que no vale como prueba ($caso)" "$TODO"
done
nuevo; fx artefactos "$BUENO"; fx run-501 "$(run_pr pull_request completed "" "$RUTA" "$REPO" "$REPO")"; pushsc
assert "run sin conclusión" "$TODO"
nuevo; fx artefactos "$BUENO" "$(artefacto "arbol-probado-$ARBOL" 502 9 9)"
fx run-501 "$(run_pr pull_request completed failure "$RUTA" "$REPO" "$REPO")"; fx run-502 "$RUN_BUENO"; pushsc
assert "dos runs, el segundo es el bueno" "$SOLO_K6"
nuevo; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; CABEZA_ENV="$OTRO" pushsc
assert "el checkout no está en el commit del push" "$TODO"
nuevo; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; ARBOL_ENV="" pushsc
assert "no se puede leer el árbol" "$TODO"
nuevo; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; GIT_FALLA=1 pushsc
assert "git falla" "$TODO"
nuevo; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; SHA_ENV="" pushsc
assert "sin SHA en el entorno" "$TODO"
nuevo; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; REPO_ENV="" pushsc
assert "sin repositorio en el entorno" "$TODO"
nuevo; fx_vacia runs; fx artefactos "$BUENO"; fx run-501 "$RUN_BUENO"; correr push
assert "con cola de fusión manda el grupo, no el árbol" "$TODO"

echo "=== pull_request ==="
pr() { nuevo; fx labels "${ETIQUETAS[@]}"; fx files "$@"; correr pull_request 77; }
ETIQUETAS=("Type: Enhancement" "Priority: Medium")

pr "tests/CaeManager.Web.Tests/ClientesTests.cs" "tests/CaeManager.Application.Tests/CrearTrabajadorTests.cs"
assert "PR solo de tests bUnit y unitarios: ligera" "$NADA"
pr "src/CaeManager.Web/Features/Clientes/Pages/Clientes.razor" "tests/CaeManager.Web.Tests/ClientesTests.cs"
assert "PR de pantalla (Web y bUnit): E2E" "false true false"
pr "src/CaeManager.Application/Trabajadores/CrearTrabajadorCommand.cs"
assert "PR de Application: integración y E2E" "true true false"
pr "src/CaeManager.Domain/Trabajador.cs"
assert "PR de Domain: integración" "true false false"
pr "src/CaeManager.Application/Trabajadores/CrearTrabajadorCommand.cs" "src/CaeManager.Domain/Trabajador.cs"
assert "PR de Application y Domain sin nombres sensibles" "true true false"
pr "src/CaeManager.WebOtro/A.cs" "src/CaeManager.ApplicationX/B.cs" "src/CaeManager.DomainY/C.cs"
assert "un proyecto que solo empieza igual que Web, Application o Domain no cuenta" "$NADA"
pr "tests/CaeManager.IntegrationTests/AlgoTests.cs"
assert "toca tests de integración" "true false false"
pr "src/CaeManager.Infrastructure/Persistence/AppDbContext.cs"
assert "toca Infrastructure" "true false false"
pr "src/CaeManager.Migrations.PostgreSQL/Migrations/20261009_X.cs"
assert "toca migraciones" "true false false"
pr "scripts/turno-postgres.sh"
assert "toca scripts/" "true false false"
pr "tests/CaeManager.Application.Tests/Seguridad/AutorizacionDeCarteraTests.cs"
assert "nombre con Autorizacion" "true false false"
pr "tests/CaeManager.Application.Tests/Common/IAuthorizationServiceFake.cs"
assert "nombre con Authoriz" "true false false"
pr "tests/CaeManager.Application.Tests/Carteras/AlcanceDeCarteraTests.cs"
assert "nombre con Alcance" "true false false"
pr "tests/CaeManager.Web.Tests/Components/PermisosPanelTests.cs"
assert "nombre con Permis" "true false false"
pr "src/CaeManager.Web/Components/PermisosPanel.razor"
assert "Web con nombre sensible: integración y E2E" "true true false"
pr "tests/CaeManager.Application.Tests/Tenants/TenantIdTests.cs"
assert "ruta con Tenant" "true false false"
pr "tests/CaeManager.Application.Tests/PoliticaRlsTests.cs"
assert "nombre con Rls" "true false false"
pr "tests/CaeManager.E2ETests/ClientesE2ETests.cs"
assert "toca tests E2E" "false true false"
pr "tests/CaeManager.E2ETests/X.cs" "tests/CaeManager.IntegrationTests/Y.cs"
assert "toca tests E2E y de integración" "true true false"
pr "tests/CaeManager.E2ETests/GuardaClusterDePruebas.cs"
assert "la guarda de clúster de E2E también se compila en integración" "true true false"
pr "tests/CaeManager.E2ETests/GuardaClusterDePruebas.cs.bak"
assert "solo la guarda exacta, no un fichero que empieza igual" "false true false"
pr ".github/workflows/ci.yml"
assert "toca un workflow" "$TODO"
pr ".github/actions/apt-acotado/action.yml"
assert "toca una acción compuesta del CI" "$TODO"
pr "deploy/local/docker-compose.produccion.yml"
assert "toca deploy/" "$TODO"
pr "Dockerfile"
assert "toca el Dockerfile de la raíz" "$TODO"
pr "src/CaeManager.Web/Dockerfile.dev"
assert "toca un Dockerfile en otra ruta" "$TODO"
pr "src/CaeManager.Web/CaeManager.Web.csproj"
assert "toca un .csproj (dependencias)" "$TODO"
pr "tests/CaeManager.Web.Tests/notas.csproj.bak"
assert "un .csproj.bak no es un .csproj" "$NADA"
pr "Directory.Build.props"
assert "toca Directory.Build.props" "$TODO"
pr "tests/CaeManager.Web.Tests/packages.lock.json"
assert "toca un packages.lock.json" "$TODO"
pr "global.json"
assert "toca global.json" "$TODO"
pr ".config/dotnet-tools.json"
assert "toca .config/" "$TODO"
pr "docker-entrypoint.sh"
assert "toca docker-entrypoint.sh" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; for i in $(seq 1 3000); do echo "src/CaeManager.Web/f$i.razor"; done > "$FIXTURE_DIR/files"; correr pull_request 77
assert "3000 ficheros: la API trunca la lista" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; for i in $(seq 1 2999); do echo "tests/CaeManager.Web.Tests/f$i.cs"; done > "$FIXTURE_DIR/files"; correr pull_request 77
assert "2999 ficheros de tests bUnit: ligera" "$NADA"
pr "docs/Dockerfile/notas.txt"
assert "un directorio llamado Dockerfile no es un Dockerfile" "$NADA"
pr "tests/CaeManager.Web.Tests/A.cs" "src/CaeManager.Infrastructure/B.cs"
assert "la ruta sensible va la segunda" "true false false"
nuevo; fx labels "${ETIQUETAS[@]}"; printf 'tests/CaeManager.Web.Tests/A.cs\r\ntests/CaeManager.E2ETests/B.cs\r\n' > "$FIXTURE_DIR/files"; correr pull_request 77
assert "lista con finales de línea CRLF" "false true false"

ETIQUETAS=("Type: Enhancement" "CI: completo")
pr "src/CaeManager.Web/Features/Clientes/Pages/Clientes.razor"
assert "PR ligera con etiqueta «CI: completo»" "$TODO"
ETIQUETAS=("CI: completo y algo más")
pr "tests/CaeManager.Web.Tests/ClientesTests.cs"
assert "una etiqueta que solo empieza igual no cuenta" "$NADA"
ETIQUETAS=("Type: Enhancement")

nuevo; fx labels MOCK_ERROR; fx files "src/CaeManager.Web/A.razor"; correr pull_request 77
assert "PR: no se pueden leer las etiquetas" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; fx files MOCK_ERROR; correr pull_request 77
assert "PR: no se puede leer la lista de ficheros" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; fx_vacia files; correr pull_request 77
assert "PR: lista de ficheros vacía" "$TODO"
nuevo; fx_vacia labels; fx files "tests/CaeManager.Web.Tests/A.cs"; correr pull_request 77
assert "PR sin etiquetas (respuesta vacía legítima): ligera" "$NADA"
nuevo; fx labels "${ETIQUETAS[@]}"; fx files "src/CaeManager.Web/A.razor"; correr pull_request ""
assert "PR sin número" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; fx files "src/CaeManager.Web/A.razor"; correr pull_request "77; rm -rf x"
assert "número de PR que no es un número" "$TODO"

echo "=== pull_request sin cola de fusión ==="
PESADOS_SIN_K6="true true false"
prsc() { nuevo; fx labels "${ETIQUETAS[@]}"; fx files "$@"; COLA_ENV="" correr pull_request 77; }
for cola in "" "false" "TRUE" "1"; do
  nuevo; fx labels "${ETIQUETAS[@]}"; fx files "src/CaeManager.Web/A.razor"
  COLA_ENV="$cola" correr pull_request 77
  assert "PR de Web sin cola (COLA_DE_FUSION='$cola'): integración y E2E, sin k6" "$PESADOS_SIN_K6"
  nuevo; fx labels "${ETIQUETAS[@]}"; fx files "tests/CaeManager.Web.Tests/A.cs"
  COLA_ENV="$cola" correr pull_request 77
  assert "PR solo de bUnit sin cola (COLA_DE_FUSION='$cola')" "$NADA"
done
# Lo que con cola sería «ligero» por ruta, sin cola corre integración y E2E.
prsc "src/CaeManager.Domain/Trabajador.cs"; assert "sin cola: Domain" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.E2ETests/X.cs"; assert "sin cola: tests E2E" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.IntegrationTests/Y.cs"; assert "sin cola: tests de integración" "$PESADOS_SIN_K6"
prsc "README.md"; assert "sin cola: un fichero fuera de los tests de unidad" "$PESADOS_SIN_K6"
prsc "extension/background.js"; assert "sin cola: la extensión" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.Architecture.Tests/C.cs" "tests/CaeManager.Web.Tests/js/d.test.mjs"
assert "sin cola: solo tests de bUnit y arquitectura" "$NADA"
prsc "tests/CaeManager.Web.Tests/Seguridad/AutorizacionRlsTenantTests.cs"
assert "sin cola: test bUnit con nombre sensible sigue sin entrar en las suites pesadas" "$NADA"
# Domain.Tests y Application.Tests alimentan el trinquete del núcleo, que se
# salta con la integración: sin cola no pueden saltarla.
prsc "tests/CaeManager.Domain.Tests/A.cs"; assert "sin cola: tests de Domain (trinquete del núcleo)" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.Application.Tests/B.cs"; assert "sin cola: tests de Application (trinquete del núcleo)" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.Architecture.Tests/C.cs" "tests/CaeManager.Application.Tests/B.cs"
assert "sin cola: arquitectura más Application" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.Web.Tests/A.cs" "src/CaeManager.Web/B.razor"
assert "sin cola: la ruta pesada va la segunda" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.Web.TestsOtro/A.cs"; assert "sin cola: un proyecto que solo empieza igual no cuenta" "$PESADOS_SIN_K6"
prsc "tests/CaeManager.Web.Tests/CaeManager.Web.Tests.csproj"; assert "sin cola: un .csproj de tests de unidad" "$TODO"
prsc "tests/CaeManager.Domain.Tests/packages.lock.json"; assert "sin cola: un lock de tests de unidad" "$TODO"
prsc ".github/workflows/ci.yml"; assert "sin cola: un workflow" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; printf 'tests/CaeManager.Web.Tests/A.cs\r\nsrc/CaeManager.Web/B.razor\r\n' > "$FIXTURE_DIR/files"; COLA_ENV="" correr pull_request 77
assert "sin cola: lista con finales de línea CRLF" "$PESADOS_SIN_K6"
ETIQUETAS=("Type: Enhancement" "CI: completo")
prsc "tests/CaeManager.Web.Tests/A.cs"; assert "sin cola con la etiqueta «CI: completo»" "$TODO"
ETIQUETAS=("Type: Enhancement")
nuevo; fx labels MOCK_ERROR; fx files "tests/CaeManager.Web.Tests/A.cs"; COLA_ENV="" correr pull_request 77
assert "sin cola: no se pueden leer las etiquetas" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; fx files MOCK_ERROR; COLA_ENV="" correr pull_request 77
assert "sin cola: no se puede leer la lista de ficheros" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; fx_vacia files; COLA_ENV="" correr pull_request 77
assert "sin cola: lista de ficheros vacía" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; for i in $(seq 1 3000); do echo "tests/CaeManager.Web.Tests/f$i.cs"; done > "$FIXTURE_DIR/files"; COLA_ENV="" correr pull_request 77
assert "sin cola: 3000 ficheros, la API trunca la lista" "$TODO"
nuevo; fx labels "${ETIQUETAS[@]}"; fx files "tests/CaeManager.Web.Tests/A.cs"; COLA_ENV="" correr pull_request ""
assert "sin cola: PR sin número" "$TODO"

echo
echo "Pruebas: $PRUEBAS · Fallos: $FALLOS"
(( FALLOS == 0 )) || exit 1
