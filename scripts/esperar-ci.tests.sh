#!/bin/bash
# Prueba de esperar-ci.sh sin red: un `gh` falso en el PATH sirve respuestas
# fijadas por escenario, en la MISMA forma (ya reducida con --jq) que el `gh`
# real devuelve — confirmada llamada a llamada contra el repositorio real el
# 2026-09-17 (PR #681, `deploy.yml` runs #35219497010/#35182511383) antes de
# escribir este guion.
#
# La propiedad que importa no es "el guion corre" — es que DISTINGUE los
# seis desenlaces (VERDE/ROJO/EXPULSADA_DE_COLA/TIMEOUT/OBSOLETO/INDETERMINADO) usando el
# dato correcto y no uno parecido, cubriendo las variantes de instrumento de
# Project-Hydra-Negocio/tecnico/PROTOCOLO-TURNO-NOCTURNO.md § 4.1: condición que termina antes, campo
# parecido/mecanismo distinto (mergeQueueEntry vs. checks del HEAD de la PR;
# cola vs. auto-merge) y datos ciertos del árbol equivocado (check cancelado,
# run de despliegue de un SHA ya obsoleto).
#
# Corre en CI si el job deploy-script-tests (o equivalente) lo engancha; hasta
# entonces, ejecutable a mano: bash scripts/esperar-ci.tests.sh
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="$SCRIPT_DIR/esperar-ci.sh"
REPO_TEST="Owner/repo-de-prueba"

TMP_ROOT="$(mktemp -d)"
trap 'rm -rf "$TMP_ROOT"' EXIT

MOCK_BIN="$TMP_ROOT/bin"
mkdir -p "$MOCK_BIN"
cp "$SCRIPT_DIR/gh-mock-para-tests.sh" "$MOCK_BIN/gh"
chmod +x "$MOCK_BIN/gh"
# `sleep` de verdad que además apunta cada espera, para fijar que la hay.
printf '#!/bin/bash\necho "$1" >> "$FIXTURE_DIR/esperas"\nexec %s "$@"\n' "$(command -v sleep)" > "$MOCK_BIN/sleep"
chmod +x "$MOCK_BIN/sleep"

FALLOS=0
PRUEBAS=0

# --- Utilidades de fixtures ------------------------------------------------
# fixture ENDPOINT N linea1 [linea2 ...]  -> respuesta de la llamada Nº N a
# ese endpoint (1-based). Si el guion pide más llamadas de las fixturadas, el
# mock repite la última.
fixture() {
  local endpoint="$1" n="$2"; shift 2
  mkdir -p "$FIXTURE_DIR/$endpoint"
  printf '%s\n' "$@" > "$FIXTURE_DIR/$endpoint/$n.txt"
}

fixture_vacia() {
  local endpoint="$1" n="$2"
  mkdir -p "$FIXTURE_DIR/$endpoint"
  : > "$FIXTURE_DIR/$endpoint/$n.txt"
}

nueva_fixture_dir() {
  FIXTURE_DIR="$(mktemp -d "$TMP_ROOT/fixtures.XXXXXX")"
}

# ejecutar <numero-PR> [flags del guion...]  -> deja CODIGO y SALIDA (stdout)
# --intervalo-s 1 y el timeout corto vía variable de entorno (solo de test,
# ver esperar-ci.sh) mantienen cada escenario en el orden de 1-2 s reales.
# El plazo corre en reloj real: el corto (2 s por defecto) es solo para los
# escenarios que esperan TIMEOUT o que se deciden en la primera vuelta. Los que
# necesitan más vueltas llevan 600, que no los alarga (salen al ver su
# desenlace) y evita un TIMEOUT falso con la máquina cargada.
ejecutar() {
  local pr="$1"; shift
  set +e
  SALIDA="$(FIXTURE_DIR="$FIXTURE_DIR" ESPERAR_CI_TEST_TIMEOUT_S="${TIMEOUT_S_PRUEBA:-2}" \
    PATH="$MOCK_BIN:$PATH" \
    bash "$SCRIPT" "$pr" --repo "$REPO_TEST" --intervalo-s 1 "$@" \
    2>"$TMP_ROOT/ultimo-stderr.log")"
  CODIGO=$?
  set -e
}

assert_veredicto() {
  local descripcion="$1" estado_esperado="$2" codigo_esperado="$3" contiene="${4:-}"
  PRUEBAS=$((PRUEBAS + 1))
  local linea
  linea="$(printf '%s\n' "$SALIDA" | grep '^VEREDICTO: ' || true)"
  local ok=1
  if [[ "$CODIGO" != "$codigo_esperado" ]]; then
    ok=0
  fi
  if [[ "$linea" != "VEREDICTO: $estado_esperado"* ]]; then
    ok=0
  fi
  if [[ -n "$contiene" ]] && [[ "$linea" != *"$contiene"* ]]; then
    ok=0
  fi
  if [[ "$ok" == 1 ]]; then
    echo "OK: $descripcion"
  else
    echo "FALLO: $descripcion" >&2
    echo "  esperado: estado=$estado_esperado codigo=$codigo_esperado contiene='$contiene'" >&2
    echo "  obtenido: codigo=$CODIGO salida='$linea'" >&2
    echo "  --- stderr (progreso) ---" >&2
    sed 's/^/  /' "$TMP_ROOT/ultimo-stderr.log" >&2
    FALLOS=$((FALLOS + 1))
  fi
}

BP3=("Check A" "Check B" "Check C")
fixture_reglas_main() {
  fixture REGLAS_MAIN "$1" "${BP3[@]}"
}

echo "=== --hasta checks: VERDE cuando los tres obligatorios pasan ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
ejecutar 100 --hasta checks
assert_veredicto "los tres obligatorios en verde -> VERDE" VERDE 0 "AAA"

echo
echo "=== Revisión Codex de #2106, ronda 2: 'gh pr checks' que escribe filas y luego falla NO da VERDE ==="
# Las tres filas llegan en pass, pero gh sale con error: la lectura puede estar
# incompleta. Mutación que lo pone en rojo: volver a `done < <(pr_checks_requeridos_tsv)`
# (el estado de gh se pierde y sale VERDE).
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 "MOCK_PARCIAL_ERROR" $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
ejecutar 153 --hasta checks
assert_veredicto "filas en pass seguidas de un fallo de gh -> TIMEOUT, no VERDE" TIMEOUT 3 "sin una lectura completa"

# Un check en fail es un ROJO cierto aunque gh salga con error (revisión puente,
# ronda 3): no se degrada a TIMEOUT.
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 "MOCK_PARCIAL_ERROR" $'Check A\tpass' $'Check B\tfail'
ejecutar 155 --hasta checks
assert_veredicto "fila fail con gh saliendo con error -> ROJO, no TIMEOUT" ROJO 1 "Check B"

# Si la siguiente lectura sale entera, el vigía sigue y da VERDE.
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 "MOCK_PARCIAL_ERROR" $'Check A\tpass'
fixture PR_CHECKS 2 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
TIMEOUT_S_PRUEBA=600 ejecutar 154 --hasta checks
assert_veredicto "lectura parcial descartada y la siguiente entera -> VERDE" VERDE 0 "AAA"

echo
echo "=== Alcance del CI (2026-10-09): un obligatorio saltado cuenta como satisfecho; cancelado o pendiente, no ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A	pass' $'Check B	skipping' $'Check C	pass'
ejecutar 150 --hasta checks
assert_veredicto "dos en pass y uno en skipping -> VERDE" VERDE 0 "AAA"

nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A	pass' $'Check B	skipping' $'Check C	cancel'
ejecutar 151 --hasta checks
assert_veredicto "skipping no tapa un cancel -> ROJO" ROJO 1 "Check C"

nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A	pass' $'Check B	skipping' $'Check C	pending'
ejecutar 152 --hasta checks
assert_veredicto "skipping no tapa un pending -> TIMEOUT, no VERDE" TIMEOUT 3 ""

echo
echo "=== PR recién sacada de borrador (2026-12-24): el rojo del run del borrador no es firme mientras corre el nuevo ==="
RUN_URL="https://github.com/$REPO_TEST/actions/runs"
rojo_borrador=$'Check A\tfail\t'"$RUN_URL/100/job/1"$'\tCI'
verdes_nuevos=($'Check A\tpass\t'"$RUN_URL/200/job/9"$'\tCI' $'Check B\tpass' $'Check C\tpass')
escenario_borrador() {
  nueva_fixture_dir
  fixture PR_VIEW 1 $'OPEN\tAAA\tCLEAN\t\t'
  fixture_reglas_main 1
}

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tpass' $'Check C\tpass'
fixture PR_CHECKS 2 "${verdes_nuevos[@]}"
fixture RUNS_SIN_TERMINAR 1 $'200\tCI'
TIMEOUT_S_PRUEBA=600 ejecutar 160 --hasta checks
assert_veredicto "rojo del borrador y luego verde del run nuevo -> VERDE" VERDE 0 "AAA"

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tpass' $'Check C\tpass'
fixture RUNS_SIN_TERMINAR 1 $'200\tCI'
ejecutar 161 --hasta checks
assert_veredicto "rojo del borrador con el run nuevo sin acabar -> TIMEOUT, nunca VERDE" TIMEOUT 3 "Check A=fail"

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tpass' $'Check C\tpass'
fixture RUNS_SIN_TERMINAR 1 $'200\tOtro workflow' $'100\tCI' $'90\tCI'
ejecutar 162 --hasta checks
assert_veredicto "otro workflow, el mismo run o uno anterior no aplazan el rojo -> ROJO" ROJO 1 "Check A"

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tfail\t'"$RUN_URL/200/job/8"$'\tCI' $'Check C\tpass'
fixture RUNS_SIN_TERMINAR 1 $'200\tCI'
ejecutar 165 --hasta checks
assert_veredicto "un rojo aplazado no tapa el rojo del run nuevo -> ROJO" ROJO 1 "Check B"

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tpass' $'Check C\tpass'
fixture PR_CHECKS 2 "${verdes_nuevos[@]}"
fixture_vacia RUNS_SIN_TERMINAR 1
TIMEOUT_S_PRUEBA=600 ejecutar 163 --hasta checks
assert_veredicto "el run nuevo termina entre las dos lecturas -> VERDE" VERDE 0 "AAA"

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tpass' $'Check C\tpass'
fixture RUNS_SIN_TERMINAR 1 "MOCK_ERROR"
TIMEOUT_S_PRUEBA=600 ejecutar 164 --hasta checks
assert_veredicto "sin poder leer los runs no se decide -> INDETERMINADO" INDETERMINADO 5 "Check A"

# Tres rojos y un solo fallo de lectura: cuenta uno por vuelta, no uno por rojo.
escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tfail\t'"$RUN_URL/100/job/2"$'\tCI' $'Check C\tfail\t'"$RUN_URL/100/job/3"$'\tCI'
fixture PR_CHECKS 2 "${verdes_nuevos[@]}"
fixture RUNS_SIN_TERMINAR 1 "MOCK_ERROR"
TIMEOUT_S_PRUEBA=600 ejecutar 168 --hasta checks
assert_veredicto "un corte de la API con tres rojos se reintenta -> VERDE" VERDE 0 "AAA"

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check B\tpass' $'Check C\tpass'
fixture PR_CHECKS 2 "$rojo_borrador" $'Check B\tpass' $'Check C\tpass'
fixture PR_CHECKS 3 "${verdes_nuevos[@]}"
fixture_vacia RUNS_SIN_TERMINAR 1
fixture RUNS_SIN_TERMINAR 2 $'200\tCI'
TIMEOUT_S_PRUEBA=600 ejecutar 166 --hasta checks
assert_veredicto "el run nuevo aparece entre las dos lecturas -> VERDE" VERDE 0 "AAA"
PRUEBAS=$((PRUEBAS + 1))
if [[ "$(wc -l < "$FIXTURE_DIR/esperas")" -eq 2 ]]; then
  echo "OK: espera un intervalo antes de releer un rojo, y otro antes de la vuelta siguiente"
else
  echo "FALLO: se esperaban 2 esperas y hubo $(wc -l < "$FIXTURE_DIR/esperas")" >&2
  FALLOS=$((FALLOS + 1))
fi

escenario_borrador
fixture PR_CHECKS 1 "$rojo_borrador" $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
fixture RUNS_SIN_TERMINAR 1 $'200\tCI'
ejecutar 167 --hasta checks
assert_veredicto "otra fila en verde con el mismo nombre no tapa el rojo aplazado -> TIMEOUT" TIMEOUT 3 "Check A=fail"

echo
echo "=== 'Condición que termina antes': NO da VERDE con checks solo parcialmente en pass ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture_reglas_main 2
# Primera consulta: A ya en pass, B y C aún pendientes — un guion que se
# conformara con "al menos uno en pass" o "el primero de la lista" daría
# VERDE aquí, que sería falso.
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpending' $'Check C\tpending'
fixture PR_CHECKS 2 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
TIMEOUT_S_PRUEBA=600 ejecutar 101 --hasta checks
assert_veredicto "solo tras la segunda vuelta, con los tres en pass, sale VERDE" VERDE 0 ""
PRUEBAS=$((PRUEBAS + 1))
if grep -q "aún no completos" "$TMP_ROOT/ultimo-stderr.log"; then
  echo "OK: el progreso quedó registrado como incompleto en la primera vuelta"
else
  echo "FALLO: no se registró la espera de la primera vuelta (¿el guion decidió con datos parciales?)" >&2
  FALLOS=$((FALLOS + 1))
fi

echo
echo "=== 'Datos del árbol equivocado': un check CANCELADO en el HEAD vigente es ROJO, no 'sigue corriendo' ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tcancel' $'Check C\tpending'
ejecutar 102 --hasta checks
assert_veredicto "check B cancelado -> ROJO inmediato" ROJO 1 "Check B"

echo
echo "=== check obligatorio ausente: nunca aparece -> TIMEOUT lo nombra, no un falso 'terminado' ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
# Check C nunca llega a existir como check run (workflow que nunca se disparó).
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass'
ejecutar 103 --hasta checks
assert_veredicto "Check C nunca aparece -> TIMEOUT" TIMEOUT 3 "Check C"

echo
echo "=== PR cerrada sin fusionar -> ROJO, en cualquier fase pedida ==="
nueva_fixture_dir
fixture PR_VIEW 1 "CLOSED	AAA	CLOSED		"
ejecutar 104 --hasta despliegue
assert_veredicto "PR cerrada sin fusionar -> ROJO" ROJO 1 "cerrada sin fusionar"

echo
echo "=== 'Campo parecido, mecanismo distinto': mergeStateStatus=CLEAN NO es estar en cola ni fusionada ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
# mergeStateStatus se queda en CLEAN (mergeable, sin conflicto) en TODAS las
# vueltas de fase merge — eso no implica fusión. Solo el cambio de PR_VIEW a
# MERGED (llamada 3) debe producir el VERDE.
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 3 "MERGED	AAA	MERGED	SHAFUSION	2026-09-17T10:00:00Z"
fixture MERGE_QUEUE 1 $'QUEUED\tSINT1\tPENDING'
fixture MERGE_QUEUE 2 $'AWAITING_CHECKS\tSINT1\tSUCCESS'
TIMEOUT_S_PRUEBA=600 ejecutar 105 --hasta merge
assert_veredicto "espera la fusión real, no el mergeStateStatus" VERDE 0 "SHAFUSION"

echo
echo "=== EXPULSADA_DE_COLA: mergeQueueEntry pasa a NULL con un evento de expulsión reciente ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 3 "OPEN	AAA	CLEAN		"
fixture MERGE_QUEUE 1 $'QUEUED\tSINT1\tPENDING'
fixture MERGE_QUEUE 2 "NULL"
fixture TIMELINE 1 $'2099-01-01T00:00:00Z\tfailed_checks'
TIMEOUT_S_PRUEBA=600 ejecutar 106 --hasta merge
assert_veredicto "expulsión detectada por el evento de timeline, no adivinada" EXPULSADA_DE_COLA 2 "failed_checks"

echo
# --- Salir de la cola con motivo `merged` es un ÉXITO (2026-09-20, PR #758) ---
# Orden de llamadas a PR_VIEW hasta la relectura que hace fase_merge al ver la
# cola en NULL: 1 lectura inicial, 2 vuelta de checks, 3 relectura antes del
# VERDE de checks, 4 arranque de fase_merge, 5 cabeza de vuelta, 6 RELECTURA.
# Las fixtures 1-5 son OPEN a propósito: la fusión "cae" entre la lectura de la
# PR y la de la cola, que es exactamente el hueco en que #758 fue declarada
# expulsada estando fusionada.
PR_ABIERTA=$'OPEN\tAAA\tCLEAN\t\t'
PR_FUSIONADA=$'MERGED\tAAA\tMERGED\tSHAFUSION\t2026-09-20T18:18:55Z'
fixtures_carrera_fusion() {
  # $1 = lo que devuelve la relectura (llamada 6); $2 = la llamada 7 (cabeza
  # de la vuelta siguiente)
  nueva_fixture_dir
  local i
  for i in 1 2 3 4 5; do fixture PR_VIEW "$i" "$PR_ABIERTA"; done
  fixture PR_VIEW 6 "$1"
  fixture PR_VIEW 7 "$2"
  fixture_reglas_main 1
  fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
  fixture MERGE_QUEUE 1 "NULL"
}

echo "=== Salida de cola con motivo 'merged' y la PR ya MERGED: VERDE con su commit de fusión, no EXPULSADA ==="
fixtures_carrera_fusion "$PR_FUSIONADA" "$PR_FUSIONADA"
fixture TIMELINE 1 $'2099-01-01T00:00:00Z\tmerged'
TIMEOUT_S_PRUEBA=600 ejecutar 120 --hasta merge
assert_veredicto "motivo=merged + PR MERGED -> VERDE (regresión #758)" VERDE 0 "SHAFUSION"

echo
echo "=== Motivo 'merged' pero la PR aún figura OPEN: no es expulsión, se espera y acaba VERDE ==="
fixtures_carrera_fusion "$PR_ABIERTA" "$PR_FUSIONADA"
fixture TIMELINE 1 $'2099-01-01T00:00:00Z\tmerged'
TIMEOUT_S_PRUEBA=600 ejecutar 121 --hasta merge
assert_veredicto "motivo=merged con la PR aún sin reflejarlo -> espera, luego VERDE" VERDE 0 "SHAFUSION"

echo
echo "=== Motivo 'merged' y la PR NUNCA llega a MERGED: TIMEOUT acotado, por la rama prevista; nunca EXPULSADA ni VERDE ==="
fixtures_carrera_fusion "$PR_ABIERTA" "$PR_ABIERTA"
fixture TIMELINE 1 $'2099-01-01T00:00:00Z\tmerged'
TIMEOUT_S_PRUEBA=8 ejecutar 122 --hasta merge
assert_veredicto "merged sin fusión visible -> TIMEOUT, no EXPULSADA" TIMEOUT 3 ""
PRUEBAS=$((PRUEBAS + 1))
if grep -q 'motivo=merged pero la PR aún no figura fusionada' "$TMP_ROOT/ultimo-stderr.log"; then
  echo "OK: el TIMEOUT pasó por la rama de 'merged' (no por otra vía)"
else
  echo "FALLO: el TIMEOUT no pasó por la rama de 'merged'; stderr:" >&2
  sed 's/^/  /' "$TMP_ROOT/ultimo-stderr.log" >&2
  FALLOS=$((FALLOS + 1))
fi

echo
echo "=== El estado real de la PR manda sobre el motivo: MERGED con motivo 'manual' -> VERDE ==="
fixtures_carrera_fusion "$PR_FUSIONADA" "$PR_FUSIONADA"
fixture TIMELINE 1 $'2099-01-01T00:00:00Z\tmanual'
TIMEOUT_S_PRUEBA=600 ejecutar 123 --hasta merge
assert_veredicto "PR MERGED en la relectura -> VERDE aunque el motivo no sea 'merged'" VERDE 0 "SHAFUSION"

echo
echo "=== Motivos de fallo reales, y uno desconocido, siguen siendo EXPULSADA_DE_COLA (lado seguro) ==="
# Valores medidos en 470 eventos reales del repositorio el 2026-09-20, salvo
# `motivo_nuevo_de_github`, inventado a propósito: `reason` es un String libre,
# no un enum, y lo que no se reconoce debe caer del lado del rojo.
n=124
for motivo in failed_checks merge_conflict checks_timed_out manual motivo_nuevo_de_github ""; do
  fixtures_carrera_fusion "$PR_ABIERTA" "$PR_ABIERTA"
  fixture TIMELINE 1 $'2099-01-01T00:00:00Z\t'"$motivo"
  TIMEOUT_S_PRUEBA=600 ejecutar "$n" --hasta merge
  assert_veredicto "motivo='$motivo' con la PR OPEN -> EXPULSADA_DE_COLA" EXPULSADA_DE_COLA 2 "motivo=\"$motivo\""
  n=$((n + 1))
done

echo
echo "=== auto-merge NO es cola: mergeQueueEntry siempre NULL, sin evento de expulsión -> TIMEOUT, nunca VERDE ni EXPULSADA ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
fixture MERGE_QUEUE 1 "NULL"
fixture TIMELINE 1 "NINGUNO"
ejecutar 107 --hasta merge
assert_veredicto "nunca entró en cola (aunque tuviera auto-merge armado aparte) -> TIMEOUT" TIMEOUT 3 ""

echo
echo "=== Despliegue VERDE: 'Desplegar a staging' concluye success sobre el SHA de fusión ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHAOK	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 $'999\tcompleted\tsuccess\t2026-09-17T10:05:00Z'
fixture RUN_VIEW_JOBS 1 $'Desplegar a staging\tcompleted\tsuccess' $'Aprobar despliegue a producción\tcompleted\tsuccess'
ejecutar 108 --hasta despliegue
assert_veredicto "staging en verde -> VERDE" VERDE 0 "999"

echo
echo "=== Despliegue ROJO: 'Desplegar a staging' falla y NO es por SHA obsoleto ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHAMAL	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 $'998\tcompleted\tfailure\t2026-09-17T10:05:00Z'
fixture RUN_VIEW_JOBS 1 $'Desplegar a staging\tcompleted\tfailure'
fixture RUN_LOG_FAILED 1 "algo se rompió compilando la imagen, nada que ver con la punta de main"
ejecutar 109 --hasta despliegue
assert_veredicto "falla real de staging -> ROJO, no OBSOLETO" ROJO 1 "Desplegar a staging"

echo
echo "=== OBSOLETO: el run de Desplegar se descarta porque main avanzó (mensaje literal de deploy.yml) ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHAVIEJO	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 $'997\tcompleted\tfailure\t2026-09-17T10:05:00Z'
fixture RUN_VIEW_JOBS 1 $'Desplegar a staging\tcompleted\tfailure'
fixture RUN_LOG_FAILED 1 '::error::run obsoleto para despliegue — SHAVIEJO ya no es la punta de main (SHANUEVO)'
ejecutar 110 --hasta despliegue
assert_veredicto "mensaje de run obsoleto en el log -> OBSOLETO, no ROJO" OBSOLETO 4 "997"

echo
echo "=== Revisión Codex de #2106: un fallo leyendo el log NO se clasifica como ROJO (ni como OBSOLETO) ==="
# Primera lectura del log falla (MOCK_ERROR); la segunda trae el mensaje de
# obsoleto. Antes el fallo de `gh` se leía como «no obsoleto» y salía ROJO.
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHAVIEJO	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 $'993\tcompleted\tfailure\t2026-09-17T10:05:00Z'
fixture RUN_VIEW_JOBS 1 $'Desplegar a staging\tcompleted\tfailure'
fixture RUN_LOG_FAILED 1 "MOCK_ERROR"
fixture RUN_LOG_FAILED 2 '::error::run obsoleto para despliegue — SHAVIEJO ya no es la punta de main (SHANUEVO)'
TIMEOUT_S_PRUEBA=600 ejecutar 125 --hasta despliegue
assert_veredicto "log ilegible una vez y luego obsoleto -> OBSOLETO tras reintentar" OBSOLETO 4 "993"

# Si el log no se puede leer nunca, INDETERMINADO: no se sabe si es ROJO u OBSOLETO.
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHAVIEJO	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 $'992\tcompleted\tfailure\t2026-09-17T10:05:00Z'
fixture RUN_VIEW_JOBS 1 $'Desplegar a staging\tcompleted\tfailure'
fixture RUN_LOG_FAILED 1 "MOCK_ERROR"
TIMEOUT_S_PRUEBA=600 ejecutar 126 --hasta despliegue
assert_veredicto "log siempre ilegible -> INDETERMINADO, no ROJO" INDETERMINADO 5 "run_log_failed"

echo
echo "=== 'Datos del árbol equivocado' (despliegue): un run todavía no existe para el SHA -> sigue esperando, no falso VERDE ni falso OBSOLETO ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHANUEVO	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 "NINGUNO"
fixture RUN_LIST 2 "NINGUNO"
fixture RUN_LIST 3 $'1000\tcompleted\tsuccess\t2026-09-17T10:06:00Z'
fixture RUN_VIEW_JOBS 1 $'Desplegar a staging\tcompleted\tsuccess'
TIMEOUT_S_PRUEBA=600 ejecutar 111 --hasta despliegue
assert_veredicto "espera a que el run de Desplegar exista antes de fallar u opinar" VERDE 0 "1000"

echo
echo "=== TIMEOUT de despliegue: el run nunca llega, último estado observado se informa (no 'terminó') ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHALENTO	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 "NINGUNO"
ejecutar 112 --hasta despliegue
assert_veredicto "sin run tras agotar el tiempo -> TIMEOUT con el último estado" TIMEOUT 3 "SHALENTO"

echo
echo "=== Revisión Codex (2026-09-17), P1: staging concluye mientras el run global sigue 'in_progress' ==="
echo "    esperando la aprobación humana de producción — no debe dar TIMEOUT por eso ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHASTAGINGOK	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 $'995\tin_progress\t\t2026-09-17T10:05:00Z'
fixture RUN_LIST 2 $'995\tin_progress\t\t2026-09-17T10:05:00Z'
# El run global sigue "in_progress" (esperando el job de aprobación) en TODAS
# las vueltas de RUN_LIST de este escenario, pero el job de staging ya
# concluyó en la primera consulta de jobs.
fixture RUN_VIEW_JOBS 1 $'Desplegar a staging\tcompleted\tsuccess' $'Aprobar despliegue a producción\tin_progress\t'
TIMEOUT_S_PRUEBA=600 ejecutar 113 --hasta despliegue
assert_veredicto "staging ya en verde aunque el run siga esperando aprobación -> VERDE, no TIMEOUT" VERDE 0 "995"

echo
echo "=== Revisión Codex (2026-09-17), P1: un fallo transitorio leyendo los jobs NO se infiere de la conclusión agregada ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MERGED	AAA	MERGED	SHAJOBSFALLAN	2026-09-17T10:00:00Z"
fixture RUN_LIST 1 $'994\tcompleted\tsuccess\t2026-09-17T10:05:00Z'
fixture RUN_LIST 2 $'994\tcompleted\tsuccess\t2026-09-17T10:05:00Z'
# `gh run view --json jobs` falla la primera vez (mock: MOCK_ERROR) aunque la
# conclusión AGREGADA del run ya diga "success" — un guion que se fiara de esa
# agregada daría VERDE sin haber visto que staging de verdad pasó. Solo tras
# poder leer los jobs de verdad (segunda vuelta) debe decidir.
fixture RUN_VIEW_JOBS 1 "MOCK_ERROR"
fixture RUN_VIEW_JOBS 2 $'Desplegar a staging\tcompleted\tsuccess'
TIMEOUT_S_PRUEBA=600 ejecutar 114 --hasta despliegue
assert_veredicto "fallo de lectura de jobs no se disfraza de VERDE por la agregada" VERDE 0 "994"
PRUEBAS=$((PRUEBAS + 1))
if grep -q "sin inferir nada de la conclusión agregada" "$TMP_ROOT/ultimo-stderr.log"; then
  echo "OK: el fallo de lectura de jobs quedó registrado como tal, no como 'sigue corriendo'"
else
  echo "FALLO: no se registró el fallo de lectura de jobs" >&2
  FALLOS=$((FALLOS + 1))
fi

echo
echo "=== Revisión Codex (2026-09-17), P2: un fallo de API leyendo las reglas de main NO se confunde con 'cero checks obligatorios' ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
# Las tres primeras consultas a las reglas de main fallan (403/rate-limit
# simulados), que es todo el margen de reintentos: el guion debe decir que no
# pudo leer, nunca VEREDICTO: TIMEOUT — que dejaría pensar que el problema fue
# esperar a CI.
fixture REGLAS_MAIN 1 "MOCK_ERROR"
fixture REGLAS_MAIN 2 "MOCK_ERROR"
fixture REGLAS_MAIN 3 "MOCK_ERROR"
TIMEOUT_S_PRUEBA=600 ejecutar 115 --hasta checks
# 2026-09-24: con la PR ya leída, esto dejó de ser 64 sin veredicto — es
# INDETERMINADO (5), nunca TIMEOUT: el problema fue leer la API, no esperar.
assert_veredicto "fallo persistente leyendo las reglas de main -> INDETERMINADO, no TIMEOUT ni 64 mudo" INDETERMINADO 5 "lectura=reglas_main"

echo
echo "=== 2026-12-24: las reglas de main responden bien pero SIN obligatorios -> INDETERMINADO, ni VERDE ni TIMEOUT ==="
# Es lo que devuelve el endpoint de reglas si la rama no tiene ningún ruleset.
# Todos los checks informados están en pass: con la lista vacía, nada los exige.
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_vacia REGLAS_MAIN 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
TIMEOUT_S_PRUEBA=600 ejecutar 118 --hasta checks
assert_veredicto "lista de obligatorios vacía -> INDETERMINADO, no VERDE" INDETERMINADO 5 "lectura=reglas_main"

# Una lectura cortada a medias trae solo parte de los obligatorios: se descarta
# entera. Con Check C pendiente, fiarse de ella daría un VERDE falso.
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture REGLAS_MAIN 1 "MOCK_PARCIAL_ERROR" "Check A" "Check B"
fixture_reglas_main 2
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpending'
fixture PR_CHECKS 2 $'Check A\tpass' $'Check B\tpass' $'Check C\tfail'
TIMEOUT_S_PRUEBA=600 ejecutar 119 --hasta checks
assert_veredicto "lista de obligatorios a medias descartada -> manda Check C" ROJO 1 "Check C"

echo
echo "=== 2ª pasada de Codex (2026-09-17), P2: HEAD sustituido en la ventana estrecha ENTRE leer los checks y declarar VERDE ==="
nueva_fixture_dir
# Llamada 1 (global, antes de entrar en fase_checks): AAA.
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
# Llamada 2 (inicio de la 1ª vuelta del bucle): SIGUE en AAA — coincide con
# head_vigilado, así que el bucle NO detecta ningún cambio todavía y sigue
# adelante a leer los checks como si AAA fuera a estar vigente.
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
# Llamada 3: la relectura que este arreglo añade JUSTO ANTES de declarar
# VERDE. Aquí, y solo aquí, aparece el push nuevo (BBB) — la ventana estrecha
# que Codex señaló entre "los checks ya dieron pass" y "se declara VERDE".
fixture PR_VIEW 3 "OPEN	BBB	CLEAN		"
# Llamada 4 (inicio de la 2ª vuelta, ya con head_vigilado=BBB) y llamada 5
# (relectura previa al VERDE de esa vuelta): ambas confirman BBB.
fixture PR_VIEW 4 "OPEN	BBB	CLEAN		"
fixture PR_VIEW 5 "OPEN	BBB	CLEAN		"
fixture_reglas_main 1
fixture_reglas_main 2
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
fixture PR_CHECKS 2 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
TIMEOUT_S_PRUEBA=600 ejecutar 116 --hasta checks
assert_veredicto "el VERDE final habla del HEAD BBB, no del AAA ya sustituido" VERDE 0 "BBB"
PRUEBAS=$((PRUEBAS + 1))
if [[ "$SALIDA" != *"VEREDICTO: VERDE"*"AAA"* ]]; then
  echo "OK: no se coló el HEAD viejo (AAA) en el veredicto"
else
  echo "FALLO: el veredicto sigue mencionando el HEAD ya sustituido (AAA)" >&2
  FALLOS=$((FALLOS + 1))
fi

echo
echo "=== 2ª pasada de Codex (2026-09-17), P2: fallo de GraphQL en la cola NO se confunde con TIMEOUT ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 3 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 4 "OPEN	AAA	CLEAN		"
fixture MERGE_QUEUE 1 "MOCK_ERROR"
fixture MERGE_QUEUE 2 "MOCK_ERROR"
fixture MERGE_QUEUE 3 "MOCK_ERROR"
TIMEOUT_S_PRUEBA=600 ejecutar 117 --hasta merge
assert_veredicto "fallo persistente de GraphQL en la cola -> INDETERMINADO, no TIMEOUT ni 64 mudo" INDETERMINADO 5 "lectura=merge_queue"

echo
echo "=== Bug 2026-09-24 (PR #868): la LECTURA INICIAL de una PR ilegible sigue fallando rápido con 64 ==="
nueva_fixture_dir
fixture PR_VIEW 1 "MOCK_ERROR"
TIMEOUT_S_PRUEBA=600 ejecutar 130 --hasta merge
PRUEBAS=$((PRUEBAS + 1))
if [[ "$CODIGO" == "64" ]] && ! grep -q '^VEREDICTO:' <<<"$SALIDA" \
   && ! grep -q "releyendo" "$TMP_ROOT/ultimo-stderr.log"; then
  echo "OK: PR ilegible desde el principio -> 64 sin VEREDICTO y sin reintentos"
else
  echo "FALLO: se esperaba 64 inmediato sin VEREDICTO — obtenido código=$CODIGO salida='$SALIDA'" >&2
  FALLOS=$((FALLOS + 1))
fi

echo
echo "=== Bug 2026-09-24 (PR #868): fallo transitorio de gh pr view en la fase checks se reintenta ==="
nueva_fixture_dir
# 1: lectura inicial. 2: primera vuelta de fase_checks — falla. 3: reintento,
# recuperado. 4: relectura previa al VERDE.
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 2 "MOCK_ERROR"
fixture PR_VIEW 3 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 4 "OPEN	AAA	CLEAN		"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
TIMEOUT_S_PRUEBA=600 ejecutar 131 --hasta checks
assert_veredicto "un gh pr view fallido a mitad de fase checks no mata al vigía" VERDE 0 "AAA"

echo
echo "=== Bug 2026-09-24 (PR #868): fallo transitorio en la fase merge (PR en cola) se reintenta hasta ver MERGED ==="
nueva_fixture_dir
# 1: inicial. 2-3: fase checks (vuelta + relectura previa al VERDE).
# 4: inicio de fase_merge. 5 y 6: la vuelta del bucle falla dos veces
# seguidas — lo observado en #868 — y 7: gh se recupera y la PR ya está MERGED.
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 3 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 4 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 5 "MOCK_ERROR"
fixture PR_VIEW 6 "MOCK_ERROR"
fixture PR_VIEW 7 "MERGED	AAA	MERGED	SHAFUSION	2026-09-24T10:00:00Z"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
fixture MERGE_QUEUE 1 $'AWAITING_CHECKS\tSINT1\tPENDING'
TIMEOUT_S_PRUEBA=600 ejecutar 132 --hasta merge
assert_veredicto "dos fallos seguidos de gh pr view y recuperación -> VERDE con el SHA de fusión" VERDE 0 "SHAFUSION"
PRUEBAS=$((PRUEBAS + 1))
if [[ "$(grep -c 'ERROR releyendo la PR' "$TMP_ROOT/ultimo-stderr.log")" == "2" ]]; then
  echo "OK: los dos fallos transitorios quedaron registrados como reintentos"
else
  echo "FALLO: se esperaban exactamente 2 reintentos registrados" >&2
  FALLOS=$((FALLOS + 1))
fi

echo
echo "=== Bug 2026-09-24 (PR #868): fallo PERSISTENTE de gh pr view a mitad de espera -> INDETERMINADO con el último estado, nunca sin VEREDICTO ==="
nueva_fixture_dir
fixture PR_VIEW 1 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 2 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 3 "OPEN	AAA	CLEAN		"
fixture PR_VIEW 4 "OPEN	AAA	BLOCKED		"
# 5 en adelante: el mock repite la última fixture, así que gh falla siempre.
fixture PR_VIEW 5 "MOCK_ERROR"
fixture_reglas_main 1
fixture PR_CHECKS 1 $'Check A\tpass' $'Check B\tpass' $'Check C\tpass'
# El timeout global (600 s) queda muy por encima de los 5 intentos (~5 s, o
# ~1 min en una máquina cargada): la salida tiene que venir del tope de
# reintentos, no del reloj — por eso se exige "falló 5 veces".
TIMEOUT_S_PRUEBA=600 ejecutar 133 --hasta merge
assert_veredicto "gh pr view caído de forma persistente -> INDETERMINADO (5), no TIMEOUT" INDETERMINADO 5 "lectura=pr_view"
assert_veredicto "el INDETERMINADO dice la fase" INDETERMINADO 5 "fase=merge"
assert_veredicto "el INDETERMINADO dice cuántas veces falló" INDETERMINADO 5 "falló 5 veces"
assert_veredicto "el INDETERMINADO lleva la última lectura buena" INDETERMINADO 5 "estado=OPEN head=AAA mergeStateStatus=BLOCKED"

echo
echo "Pruebas: $PRUEBAS · Fallos: $FALLOS"
(( FALLOS == 0 )) || exit 1
