#!/bin/bash
# Espera CI/cola de merge/despliegue de una PR y devuelve UN veredicto parseable.
#
# Por qué existe (Turno nocturno 2026-09-18, T4): sondear "¿ya terminó CI?" desde
# el propio modelo, mensaje a mensaje, generó cientos de "Esperando..." en una
# sesión anterior y no distinguía los fallos de instrumento medidos en
# Project-Hydra-Negocio/tecnico/PROTOCOLO-TURNO-NOCTURNO.md § 4.1. Este guion se lanza UNA vez, en segundo
# plano, y hace él solo todo el sondeo — el modelo no debe invocarlo en bucle.
#
# Uso:
#   scripts/esperar-ci.sh <numero-PR> [--hasta checks|merge|despliegue]
#                         [--timeout-min N] [--intervalo-s N] [--repo OWNER/REPO]
#
#   --hasta checks     Espera solo a que los checks OBLIGATORIOS del HEAD
#                       vigente de la PR terminen (verde o rojo).
#   --hasta merge       Además, espera a que la PR entre en la cola de fusión
#                       de GitHub (NO auto-merge: son mecanismos distintos, ver
#                       más abajo) y a que la cola la fusione de verdad.
#   --hasta despliegue  (por defecto) Además, espera al run del workflow
#                       "Desplegar" sobre el commit de fusión, hasta que el job
#                       "Desplegar a staging" concluya (nunca espera la
#                       aprobación humana de producción: sería un bloqueo sin
#                       límite razonable, y no lo exige el objetivo de este
#                       guion — declarado como hueco, ver el test).
#
#   --timeout-min N     Por defecto 240 (4 h). Cubre cola de merge congestionada
#                       (ver memoria de sesión hydra-merge-queue-congestion-github-side, ~1h20
#                       medida) más CI completo más despliegue.
#   --intervalo-s N     Por defecto 45. No bajar de esto: cada vuelta hace hasta
#                       4 llamadas a la API de GitHub.
#   --repo OWNER/REPO   Por defecto, el repositorio de `gh` en el directorio
#                       actual (`gh repo view`).
#
# Salida: líneas de progreso en fecha ISO a stderr; UNA línea final a stdout
# con el contrato `VEREDICTO: <ESTADO> <detalle...>` y el código de salida
# correspondiente:
#
#   VERDE               0   Lo pedido con --hasta terminó bien.
#   ROJO                1   Un check, la cola o un job de despliegue fallaron.
#   EXPULSADA_DE_COLA   2   La cola de fusión expulsó la PR (no un fallo de check).
#                           Salir de la cola con motivo `merged` NO es expulsión:
#                           es la fusión, y da VERDE. El estado real de la PR
#                           manda; todo motivo no reconocido cuenta como expulsión.
#   TIMEOUT             3   Se agotó --timeout-min sin ver un desenlace. La
#                           línea lleva el ÚLTIMO ESTADO OBSERVADO, nunca un
#                           "terminó" disfrazado (§ 3 protocolo-hydra-verificacion:
#                           "un vigía que agota su tiempo sin observar el
#                           suceso sale con código 0" es exactamente lo que
#                           este código de salida evita).
#   OBSOLETO            4   El run de "Desplegar" se descartó: en un segundo
#                           intento (del CI o del propio run), o por la vía
#                           manual, su commit ya no era la punta de `main`; o el
#                           servidor ya tenía uno posterior.
#   INDETERMINADO       5   Ya se estaba vigilando la PR y una lectura de `gh`
#                           (la PR, las reglas de main, los runs en curso de
#                           una PR en rojo, la cola de fusión o el log de un
#                           despliegue a staging fallido)
#                           siguió fallando tras los reintentos acotados. NO
#                           dice nada del desenlace: la PR puede seguir en cola
#                           o haberse fusionado. La línea lleva la lectura que
#                           falló y el ÚLTIMO ESTADO OBSERVADO; hay que volver
#                           a lanzar el vigía, nunca darlo por bueno. Es
#                           distinto de TIMEOUT a propósito: "CI tardó
#                           demasiado" y "no pude leer" piden reacciones
#                           distintas.
#
# Un error de USO o de ENTORNO (PR inexistente, --hasta inválido, `gh` sin
# autenticar) sale con código 64 y NUNCA imprime una línea `VEREDICTO:` — un
# consumidor que solo mire el prefijo `VEREDICTO:` no debe poder confundir
# "no pude ni empezar a mirar" con uno de los desenlaces de arriba.
# Eso vale para la PRIMERA lectura de la PR. Una vez empezada la vigilancia,
# un fallo de lectura de `gh` (los de la lista de INDETERMINADO, arriba) se
# reintenta de forma acotada y, si persiste, SIEMPRE termina en
# `VEREDICTO: INDETERMINADO` (5) — nunca en 64 sin veredicto. Medido el
# 2026-09-24: dos vigías de la PR #868 con --hasta merge murieron con 64 a
# mitad de la espera, con la PR en cola, y la PR acabó MERGED; y lanzado
# entubado (`| tail`) sin `pipefail`, un 64 se ve como código 0 —
# indistinguible de VERDE para quien solo mira `$?`.
#
# --- Las tres trampas de instrumento que este guion evita a propósito -------
#
# 1. "Condición que termina antes" (§ 4.1): el HEAD de la PR puede cambiar a
#    mitad de espera (push nuevo). Cada vuelta relee `headRefOid`; si cambió,
#    el progreso de checks acumulado se descarta y se avisa — los checks
#    vistos en verde eran de un commit que ya no es el HEAD.
#
# 2. "Campo parecido, mecanismo distinto" (§ 4.1): `autoMergeRequest` (REST/
#    `gh pr view --json`) NO es pertenencia a la cola de fusión — son
#    mecanismos distintos y ese campo puede estar vacío con la PR igualmente
#    en cola. La pertenencia real se mide por GraphQL
#    `pullRequest.mergeQueueEntry`, que `gh pr view --json` ni siquiera expone
#    (confirmado: no está en la lista de campos de `gh pr view --json` en esta
#    versión de gh). Y dentro de esa propia entrada hay UNA MÁS: su
#    `headCommit` es el commit SINTÉTICO que la cola construye sobre
#    `gh-readonly-queue/main/...`, distinto del `headRefOid` de la PR — medido
#    en vivo (PR #681, 2026-09-17): los checks de la PR ya estaban en verde
#    mientras `mergeQueueEntry.headCommit.statusCheckRollup.state` seguía en
#    `PENDING`. Los checks "obligatorios" de `gh pr checks --required` solo
#    contestan la fase 1 (--hasta checks); la fase 2 vigila el rollup del
#    commit de la cola, no el de la PR.
#
# 3. "Datos ciertos del árbol equivocado" (§ 4.1): un check con `bucket=cancel`
#    en el HEAD vigente de la PR es un run cancelado que no se relanza solo
#    (p. ej. por `concurrency` al llegar un push nuevo) — se trata como ROJO,
#    nunca como "sigue corriendo". Única excepción: un rojo de un run ANTERIOR
#    cuando el mismo workflow tiene uno más nuevo sin terminar sobre ese mismo
#    commit. Pasa al sacar una PR de borrador (2026-12-24): los obligatorios
#    del borrador están en rojo a propósito (ver BORRADOR en ci.yml) y los
#    agregadores no publican el check nuevo hasta que acaban sus
#    dependencias. Antes de dar un ROJO se relee tras --intervalo-s, para que
#    el run nuevo tenga tiempo de aparecer. Y el run de "Desplegar" se busca por
#    el commit de fusión exacto de su título, nunca por "el último run del
#    workflow": un `head_sha` que ya no es la punta de `main` genera un run
#    real, con checks reales, que el propio `deploy.yml` descarta por
#    obsoleto — ver la constante MENSAJE_RUN_OBSOLETO abajo, tomada literal de
#    `deploy.yml`.
set -uo pipefail

PROG="$(basename "$0")"

log() {
  printf '[%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*" >&2
}

uso() {
  cat >&2 <<EOF
Uso: $PROG <numero-PR> [--hasta checks|merge|despliegue] [--timeout-min N]
                       [--intervalo-s N] [--repo OWNER/REPO]
EOF
  exit 64
}

# --- Argumentos ---------------------------------------------------------
PR=""
HASTA="despliegue"
TIMEOUT_MIN=240
INTERVALO_S=45
REPO=""

if [[ $# -lt 1 ]]; then
  uso
fi
PR="$1"; shift
if ! [[ "$PR" =~ ^[0-9]+$ ]]; then
  echo "$PROG: '<numero-PR>' debe ser numérico, recibido '$PR'" >&2
  uso
fi

while [[ $# -gt 0 ]]; do
  case "$1" in
    --hasta)
      HASTA="${2:-}"; shift 2 || uso
      ;;
    --timeout-min)
      TIMEOUT_MIN="${2:-}"; shift 2 || uso
      ;;
    --intervalo-s)
      INTERVALO_S="${2:-}"; shift 2 || uso
      ;;
    --repo)
      REPO="${2:-}"; shift 2 || uso
      ;;
    *)
      echo "$PROG: opción desconocida '$1'" >&2
      uso
      ;;
  esac
done

case "$HASTA" in
  checks|merge|despliegue) ;;
  *)
    echo "$PROG: --hasta debe ser checks, merge o despliegue (recibido '$HASTA')" >&2
    uso
    ;;
esac
if ! [[ "$TIMEOUT_MIN" =~ ^[0-9]+$ ]] || [[ "$TIMEOUT_MIN" -le 0 ]]; then
  echo "$PROG: --timeout-min debe ser un entero positivo" >&2
  uso
fi
if ! [[ "$INTERVALO_S" =~ ^[0-9]+$ ]] || [[ "$INTERVALO_S" -le 0 ]]; then
  echo "$PROG: --intervalo-s debe ser un entero positivo" >&2
  uso
fi

if [[ -z "$REPO" ]]; then
  REPO="$(gh repo view --json nameWithOwner --jq '.nameWithOwner' 2>/dev/null || true)"
  if [[ -z "$REPO" ]]; then
    echo "$PROG: no se pudo determinar el repositorio; usa --repo OWNER/REPO" >&2
    exit 64
  fi
fi

OWNER="${REPO%%/*}"
NOMBRE_REPO="${REPO##*/}"

TIMEOUT_S=$(( TIMEOUT_MIN * 60 ))
# Solo para el test de este guion: --timeout-min tiene granularidad de minuto,
# demasiado grosero para probar un TIMEOUT real sin esperar 60 s de verdad.
# Nunca se documenta como flag ni se usa en producción.
if [[ -n "${ESPERAR_CI_TEST_TIMEOUT_S:-}" ]]; then
  TIMEOUT_S="$ESPERAR_CI_TEST_TIMEOUT_S"
fi
INICIO_EPOCH=$(date +%s)

# Tomado literal de deploy.yml (paso "Comprobar que el SHA sigue siendo la
# punta de main") y de deploy/ci-deploy.sh (`exigir_no_retroceder`), que empiezan
# igual a propósito. Si ese mensaje cambia allí, este guion deja de detectar
# OBSOLETO y hay que actualizarlo — el test cubre la mutación.
MENSAJE_RUN_OBSOLETO="run obsoleto para despliegue"

tiempo_agotado() {
  local ahora
  ahora=$(date +%s)
  [[ $(( ahora - INICIO_EPOCH )) -ge $TIMEOUT_S ]]
}

# --- Envolturas sobre `gh`, un endpoint por función ----------------------
# Cada una imprime como mucho una línea (o varias en *_tsv de varias filas) ya
# reducida con --jq: el mock de los tests sustituye `gh` completo y devuelve
# exactamente esta forma de salida, así que el guion real y el mock comparten
# el mismo contrato observable.

pr_view_tsv() {
  gh pr view "$PR" --repo "$REPO" \
    --json state,headRefOid,mergeStateStatus,mergeCommit,mergedAt \
    --jq '[.state, .headRefOid, .mergeStateStatus, (.mergeCommit.oid // ""), (.mergedAt // "")] | @tsv' \
    2>/dev/null
}

# Los obligatorios se leen de las reglas EFECTIVAS de `main` (rulesets): desde
# el traslado del repositorio, la protección clásica de la rama no existe y su
# endpoint responde 404. Aquí llegan las reglas de todos los rulesets activos
# que alcanzan la rama, así que puede haber varias `required_status_checks`;
# --paginate para no perder ninguna si pasan de una página.
checks_requeridos_esperados() {
  gh api --paginate "repos/$REPO/rules/branches/main" \
    --jq '.[] | select(.type == "required_status_checks")
          | .parameters.required_status_checks[].context' 2>/dev/null
}

pr_checks_requeridos_tsv() {
  gh pr checks "$PR" --repo "$REPO" --required \
    --json name,bucket,link,workflow --jq '.[] | [.name, .bucket, .link, .workflow] | @tsv' \
    2>/dev/null
}

runs_sin_terminar_tsv() {
  gh api "repos/$REPO/actions/runs?head_sha=$1&event=pull_request&per_page=100" \
    --jq '.workflow_runs[] | select(.status != "completed") | [.id, .name] | @tsv' \
    2>/dev/null
}

# primer_rojo TSV -> la fila (nombre, bucket, enlace, workflow) del primer
# obligatorio en fail o cancel; vacía si no hay ninguno.
primer_rojo() {
  awk -F'\t' '$1 != "" && ($2 == "fail" || $2 == "cancel") {print; exit}' <<<"$1"
}

# juzgar_rojo FILA RUNS -> 0: es firme; 1: lo sustituirá un run más nuevo del
# mismo workflow; 2: no se sabe, porque los runs no se pudieron leer (RUNS vale
# «ilegibles»). Una fila sin enlace de run es firme.
juzgar_rojo() {
  local enlace workflow run_rojo id nombre_run
  enlace="$(cut -f3 <<<"$1")"
  workflow="$(cut -f4 <<<"$1")"
  [[ "$enlace" =~ /actions/runs/([0-9]+) ]] || return 0
  run_rojo="${BASH_REMATCH[1]}"
  [[ "$2" != "ilegibles" ]] || return 2
  while IFS=$'\t' read -r id nombre_run; do
    if [[ "$id" =~ ^[0-9]+$ && "$nombre_run" == "$workflow" ]] && (( id > run_rojo )); then
      log "fase checks: el rojo es del run $run_rojo y «$workflow» tiene otro más nuevo sin terminar ($id) — se espera a ese"
      return 1
    fi
  done <<<"$2"
  return 0
}

# rojo_firme HEAD TSV -> deja en FILA_ROJA el primer rojo firme de la lectura.
# Mira TODOS los rojos: uno aplazado no puede tapar otro que ya es definitivo.
# Los runs se leen una vez por vuelta, no una por rojo: tres vueltas seguidas sin
# poder leerlos son INDETERMINADO.
fallos_runs=0
rojo_firme() {
  local fila runs primero
  FILA_ROJA=""
  primero="$(primer_rojo "$2")"
  [[ -n "$primero" ]] || { fallos_runs=0; return 1; }
  if runs="$(runs_sin_terminar_tsv "$1")"; then
    fallos_runs=0
  else
    runs="ilegibles"
    fallos_runs=$((fallos_runs + 1))
  fi
  while IFS= read -r fila; do
    [[ -n "$(primer_rojo "$fila")" ]] || continue
    if juzgar_rojo "$fila" "$runs"; then FILA_ROJA="$fila"; return 0; fi
  done <<<"$2"
  if [[ "$runs" == "ilegibles" ]]; then
    if [[ "$fallos_runs" -ge 3 ]]; then
      salir_indeterminado runs_en_curso "fase=checks head=$1 con '$(cut -f1 <<<"$primero")' en rojo, sin poder leer si otro run lo sustituye"
    fi
    log "fase checks: hay un obligatorio en rojo, pero no se pudieron leer los runs en curso — no se decide en esta vuelta"
  fi
  return 1
}

merge_queue_entry_tsv() {
  gh api graphql -f query='
    query($owner:String!, $repo:String!, $number:Int!) {
      repository(owner:$owner, name:$repo) {
        pullRequest(number:$number) {
          mergeQueueEntry {
            state
            headCommit { oid statusCheckRollup { state } }
          }
        }
      }
    }' -f owner="$OWNER" -f repo="$NOMBRE_REPO" -F number="$PR" \
    --jq '.data.repository.pullRequest.mergeQueueEntry
          | if . == null then "NULL"
            else [.state, .headCommit.oid, (.headCommit.statusCheckRollup.state // "")] | @tsv
            end' \
    2>/dev/null
}

ultima_expulsion_cola_tsv() {
  gh api graphql -f query='
    query($owner:String!, $repo:String!, $number:Int!) {
      repository(owner:$owner, name:$repo) {
        pullRequest(number:$number) {
          timelineItems(last: 20, itemTypes: [REMOVED_FROM_MERGE_QUEUE_EVENT]) {
            nodes { ... on RemovedFromMergeQueueEvent { createdAt reason } }
          }
        }
      }
    }' -f owner="$OWNER" -f repo="$NOMBRE_REPO" -F number="$PR" \
    --jq '.data.repository.pullRequest.timelineItems.nodes
          | if length == 0 then "NINGUNO"
            else (.[-1] | [.createdAt, (.reason // "")] | @tsv)
            end' \
    2>/dev/null
}

# Por el título («Desplegar <sha>», run-name de deploy.yml) y no por headSha:
# en un run de `workflow_run` headSha es la punta de main al dispararse, y con
# dos fusiones seguidas el despliegue de la primera daría por desplegada la
# segunda.
run_desplegar_para_sha_tsv() {
  local sha="$1"
  gh run list --repo "$REPO" --workflow=deploy.yml \
    --json databaseId,displayTitle,status,conclusion,createdAt -L 30 \
    --jq "[.[] | select(.displayTitle==\"Desplegar $sha\")] | sort_by(.createdAt) | reverse
          | .[0] | if . == null then \"NINGUNO\"
            else [(.databaseId|tostring), .status, (.conclusion // \"\"), .createdAt] | @tsv
            end" \
    2>/dev/null
}

run_jobs_tsv() {
  local run_id="$1"
  gh run view "$run_id" --repo "$REPO" --json jobs \
    --jq '.jobs[] | [.name, .status, (.conclusion // "")] | @tsv' \
    2>/dev/null
}

# 0 = obsoleto, 1 = no obsoleto, 2 = no se pudo leer el log (ni sí ni no).
run_es_obsoleto() {
  local run_id="$1" log estado=0
  # Log capturado entero antes de buscar: con pipefail, `gh … | grep -q` da
  # fallo por SIGPIPE si gh sigue escribiendo tras el primer acierto. Un fallo
  # de `gh` no es «no obsoleto»: se devuelve aparte para no clasificar el run.
  # Tampoco `grep <<<`: Bash puede volcar el here-string a un fichero temporal
  # y, si no lo crea, grep no corre y su 1 se leería como «no obsoleto». Sin -q,
  # grep lee la entrada entera y el printf no escribe en una tubería cerrada;
  # cualquier estado distinto de 0 o 1 es «no se sabe».
  log="$(gh run view "$run_id" --repo "$REPO" --log-failed 2>/dev/null)" || return 2
  printf '%s\n' "$log" | grep -i -- "$MENSAJE_RUN_OBSOLETO" >/dev/null || estado=$?
  (( estado <= 1 )) || return 2
  return "$estado"
}

# --- Veredicto final: UNA línea a stdout, log de progreso a stderr -------
veredicto() {
  local estado="$1"; shift
  echo "VEREDICTO: $estado $*"
}

salir_verde()      { veredicto VERDE "$*"; exit 0; }
salir_rojo()        { veredicto ROJO "$*"; exit 1; }
salir_expulsada()   { veredicto EXPULSADA_DE_COLA "$*"; exit 2; }
salir_timeout()     { veredicto TIMEOUT "fase=$1 ultimo_estado=\"${2:-}\""; exit 3; }
salir_obsoleto()    { veredicto OBSOLETO "$*"; exit 4; }
salir_indeterminado() { veredicto INDETERMINADO "lectura=$1 ultimo_estado=\"${2:-}\""; exit 5; }

log "PR #$PR ($REPO) · esperando hasta '$HASTA' · timeout ${TIMEOUT_MIN} min · intervalo ${INTERVALO_S}s"

# =========================================================================
# FASE 0: leer el estado inicial de la PR — usada por las tres fases.
# =========================================================================
# Solo para la lectura inicial: si la PR no se puede leer ni una vez, no
# existe o no hay sesión de gh — error de entorno (64), sin veredicto.
leer_pr() {
  local linea
  linea="$(pr_view_tsv)"
  if [[ -z "$linea" ]]; then
    echo "$PROG: no se pudo leer la PR #$PR en $REPO (¿existe? ¿hay sesión de gh?)" >&2
    exit 64
  fi
  IFS=$'\t' read -r PR_ESTADO PR_HEAD PR_MERGE_STATE PR_MERGE_SHA PR_MERGED_AT <<<"$linea"
}

# Relectura dentro de los bucles de espera (2026-09-24, PR #868): la PR ya se
# leyó una vez, así que un `gh pr view` vacío aquí es un fallo transitorio de
# red/API hasta que se demuestre lo contrario. Se reintenta con espera; si
# falla MAX_FALLOS_RELECTURA veces seguidas (o se agota el timeout global
# mientras tanto), sale INDETERMINADO con el último estado que SÍ se leyó. Los PR_*
# de la última lectura buena no se tocan hasta tener una línea nueva.
MAX_FALLOS_RELECTURA=5
releer_pr() {
  local fase="$1" linea fallos=0
  while true; do
    linea="$(pr_view_tsv)"
    if [[ -n "$linea" ]]; then
      IFS=$'\t' read -r PR_ESTADO PR_HEAD PR_MERGE_STATE PR_MERGE_SHA PR_MERGED_AT <<<"$linea"
      return 0
    fi
    fallos=$((fallos + 1))
    log "fase $fase: ERROR releyendo la PR (gh pr view) — intento $fallos de $MAX_FALLOS_RELECTURA"
    if [[ "$fallos" -ge "$MAX_FALLOS_RELECTURA" ]] || tiempo_agotado; then
      salir_indeterminado pr_view "fase=$fase gh pr view falló $fallos veces seguidas; última lectura buena: estado=$PR_ESTADO head=$PR_HEAD mergeStateStatus=$PR_MERGE_STATE"
    fi
    sleep "$INTERVALO_S"
  done
}

leer_pr

if [[ "$PR_ESTADO" == "CLOSED" ]]; then
  salir_rojo "PR #$PR cerrada sin fusionar"
fi

# =========================================================================
# FASE 1: checks obligatorios del HEAD vigente.
# =========================================================================
fase_checks() {
  local head_vigilado="$PR_HEAD"
  local fallos_reglas=0
  log "fase checks: vigilando HEAD $head_vigilado"

  while true; do
    releer_pr checks
    if [[ "$PR_ESTADO" == "CLOSED" ]]; then
      salir_rojo "PR #$PR cerrada sin fusionar"
    fi
    if [[ "$PR_ESTADO" == "MERGED" ]]; then
      log "fase checks: la PR ya está fusionada (los checks obligatorios pasaron por definición)"
      return 0
    fi
    if [[ "$PR_HEAD" != "$head_vigilado" ]]; then
      log "fase checks: el HEAD cambió de $head_vigilado a $PR_HEAD — descarto el progreso anterior, ese commit ya no es el HEAD"
      head_vigilado="$PR_HEAD"
    fi

    # Sin la lista de obligatorios no hay nada que esperar: es un fallo de
    # lectura, no de CI, y agotar el timeout entero ocultaría la causa (Codex,
    # P2, 2026-09-17). Cuenta igual que `gh` falle (403, rate limit, red) que
    # el que responda bien SIN ningún obligatorio: `main` siempre los tiene, así
    # que una lista vacía significa que se está mirando donde ya no están (las
    # reglas devuelven `[]`, no un error, si la protección vuelve a mudarse).
    local esperados_texto
    if ! esperados_texto="$(checks_requeridos_esperados)" || [[ -z "$esperados_texto" ]]; then
      fallos_reglas=$((fallos_reglas + 1))
      log "fase checks: ERROR leyendo los checks obligatorios de las reglas de main (fallo de gh o lista vacía) — intento $fallos_reglas de 3"
      if [[ "$fallos_reglas" -ge 3 ]]; then
        echo "$PROG: no se pudieron leer los checks obligatorios de las reglas de main tras $fallos_reglas intentos — es un fallo de lectura o de configuración, no un TIMEOUT de CI" >&2
        salir_indeterminado reglas_main "fase=checks estado=$PR_ESTADO head=$PR_HEAD mergeStateStatus=$PR_MERGE_STATE"
      fi
      sleep "$INTERVALO_S"
      continue
    fi
    fallos_reglas=0
    mapfile -t esperados <<<"$esperados_texto"

    # Las filas de `gh pr checks` se leen enteras ANTES de interpretarlas: con
    # `done < <(pr_checks_requeridos_tsv)` el estado de gh se perdía, y una
    # salida parcial seguida de un fallo podía traer como `pass` todos los
    # esperados y dar VERDE con una lectura incompleta (revisión Codex de
    # #2106, ronda 2). Una lectura fallida no da veredicto en ningún sentido: se
    # descarta entera y se espera a la siguiente vuelta, igual que cuando gh aún
    # no informa de ningún check; el plazo total sigue acotando la espera.
    # Excepción: una fila `fail` o `cancel` es un ROJO cierto aunque la lectura
    # esté incompleta, y no se degrada a TIMEOUT si gh sale con error al haber
    # checks fallidos.
    local checks_tsv lectura_entera=1
    checks_tsv="$(pr_checks_requeridos_tsv)" || lectura_entera=0
    if rojo_firme "$head_vigilado" "$checks_tsv"; then
      # Se relee antes de decidir: el run nuevo pudo terminar entre la lectura
      # de los checks y la de los runs, y entonces su check ya sustituye al
      # rojo; o aún no existir, si la PR acaba de salir de borrador.
      sleep "$INTERVALO_S"
      checks_tsv="$(pr_checks_requeridos_tsv)" || true
      if rojo_firme "$head_vigilado" "$checks_tsv"; then
        salir_rojo "check obligatorio '$(cut -f1 <<<"$FILA_ROJA")' del HEAD $head_vigilado: $(cut -f2 <<<"$FILA_ROJA")"
      fi
      log "fase checks: el rojo ya no está o espera a otro run — se repite la vuelta"
      if tiempo_agotado; then
        salir_timeout checks "head=$head_vigilado con lecturas de checks que no coinciden"
      fi
      sleep "$INTERVALO_S"
      continue
    fi
    if [[ "$lectura_entera" -eq 0 ]]; then
      log "fase checks: 'gh pr checks' falló (o aún no informa de checks obligatorios) — se descarta esta lectura, sin decidir nada con ella"
      if tiempo_agotado; then
        salir_timeout checks "head=$head_vigilado sin una lectura completa de 'gh pr checks'"
      fi
      sleep "$INTERVALO_S"
      continue
    fi

    declare -A vistos=()
    # Un `fail` o `cancel` que llegue aquí espera a un run más nuevo: cuenta
    # como pendiente, nunca como verde.
    while IFS=$'\t' read -r nombre bucket _; do
      [[ -z "$nombre" ]] && continue
      # Dos filas con el mismo nombre: la que no está en verde manda.
      [[ "${vistos[$nombre]:-pass}" == "pass" || "${vistos[$nombre]}" == "skipping" ]] || continue
      vistos["$nombre"]="$bucket"
    done < <(printf '%s\n' "$checks_tsv")

    local faltan=() pendientes=()
    for nombre in "${esperados[@]}"; do
      if [[ -z "${vistos[$nombre]+x}" ]]; then
        faltan+=("$nombre")
      elif [[ "${vistos[$nombre]}" != "pass" && "${vistos[$nombre]}" != "skipping" ]]; then
        # `skipping` cuenta como satisfecho, igual que para GitHub: desde el
        # alcance del CI (scripts/ci-alcance.sh, 2026-10-09) una PR ligera
        # deja «Tests E2E (Playwright)» saltado a propósito, y exigir `pass`
        # dejaría este vigía esperando hasta el timeout. Solo afecta a los
        # checks del HEAD de la PR: en el grupo de fusión los pesados corren
        # siempre y el rollup de su commit se lee aparte, sin este permiso.
        pendientes+=("$nombre=${vistos[$nombre]}")
      fi
    done

    if [[ -n "$esperados_texto" && ${#faltan[@]} -eq 0 && ${#pendientes[@]} -eq 0 ]]; then
      # Releer el HEAD justo antes de declarar VERDE (Codex, P2, 2026-09-17):
      # `gh pr checks` refleja el HEAD en el momento EN QUE SE LLAMÓ, no el
      # que se leyó al principio de esta vuelta. Un push llegado entre medias
      # dejaría este VERDE hablando de un commit que ya no es el HEAD.
      releer_pr checks
      if [[ "$PR_HEAD" != "$head_vigilado" ]]; then
        log "fase checks: el HEAD cambió a $PR_HEAD justo antes de declarar VERDE sobre $head_vigilado — descartado, se repite la vuelta sobre el HEAD nuevo"
        head_vigilado="$PR_HEAD"
      elif [[ "$PR_ESTADO" == "CLOSED" ]]; then
        salir_rojo "PR #$PR cerrada sin fusionar"
      else
        log "fase checks: los ${#esperados[@]} checks obligatorios están en verde sobre $head_vigilado"
        return 0
      fi
    fi

    local detalle=""
    [[ ${#faltan[@]} -gt 0 ]] && detalle+="ausentes=[${faltan[*]}] "
    [[ ${#pendientes[@]} -gt 0 ]] && detalle+="pendientes=[${pendientes[*]}]"
    log "fase checks: aún no completos — $detalle"

    if tiempo_agotado; then
      salir_timeout checks "head=$head_vigilado $detalle"
    fi
    sleep "$INTERVALO_S"
  done
}

fase_checks

if [[ "$HASTA" == "checks" ]]; then
  salir_verde "PR #$PR: checks obligatorios en verde sobre $PR_HEAD"
fi

# =========================================================================
# FASE 2: cola de fusión real (nunca auto-merge) hasta MERGED.
# =========================================================================
SHA_FUSION=""

fase_merge() {
  releer_pr merge
  if [[ "$PR_ESTADO" == "MERGED" ]]; then
    SHA_FUSION="$PR_MERGE_SHA"
    log "fase merge: la PR ya estaba fusionada en $SHA_FUSION"
    return 0
  fi

  local inicio_fase
  inicio_fase="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  log "fase merge: esperando entrada en la cola de fusión (no auto-merge) y fusión real"

  local fallos_graphql=0 linea_cola_previa=""
  while true; do
    releer_pr merge
    if [[ "$PR_ESTADO" == "CLOSED" ]]; then
      salir_rojo "PR #$PR cerrada sin fusionar (mientras se esperaba la cola)"
    fi
    if [[ "$PR_ESTADO" == "MERGED" ]]; then
      SHA_FUSION="$PR_MERGE_SHA"
      log "fase merge: fusionada en $SHA_FUSION"
      return 0
    fi

    # Igual que con las reglas de main (Codex, P2, 2026-09-17): un fallo real
    # de la consulta GraphQL (permisos, rate limit, red) NUNCA se propaga
    # como "sigue esperando" indefinidamente — tras reintentos acotados
    # es INDETERMINADO (5), no un TIMEOUT que ocultaría la causa.
    local linea_cola
    if ! linea_cola="$(merge_queue_entry_tsv)"; then
      fallos_graphql=$((fallos_graphql + 1))
      log "fase merge: ERROR consultando la cola de fusión (GraphQL) — intento $fallos_graphql de 3"
      if [[ "$fallos_graphql" -ge 3 ]]; then
        echo "$PROG: no se pudo consultar la cola de fusión (GraphQL) tras $fallos_graphql intentos — es un fallo de entorno/permisos, no un TIMEOUT de CI" >&2
        salir_indeterminado merge_queue "fase=merge estado=$PR_ESTADO head=$PR_HEAD mergeStateStatus=$PR_MERGE_STATE cola_previa=${linea_cola_previa:-sin observar}"
      fi
      sleep "$INTERVALO_S"
      continue
    fi
    fallos_graphql=0
    linea_cola_previa="${linea_cola//$'\t'/ }"
    if [[ -z "$linea_cola" ]]; then
      log "fase merge: la cola de fusión devolvió una respuesta vacía inesperada; reintentando"
    elif [[ "$linea_cola" == "NULL" ]]; then
      local linea_expulsion
      linea_expulsion="$(ultima_expulsion_cola_tsv)"
      if [[ -n "$linea_expulsion" && "$linea_expulsion" != "NINGUNO" ]]; then
        local exp_fecha exp_motivo
        IFS=$'\t' read -r exp_fecha exp_motivo <<<"$linea_expulsion"
        if [[ "$exp_fecha" > "$inicio_fase" || "$exp_fecha" == "$inicio_fase" ]]; then
          # Salir de la cola NO es siempre un fallo: `merged` es el motivo con
          # el que la cola despide a la PR que ACABA de fusionar (medido
          # 2026-09-20: 413 de 470 eventos; #758 salió con motivo `merged` un
          # segundo antes de su `mergedAt`, y esta rama la declaró expulsada).
          # La PR se leyó al principio de la vuelta y la cola después, así que
          # la fusión pudo caer entre las dos lecturas. Por eso, ANTES de
          # clasificar: (1) el estado real de la PR manda, sea cual sea el
          # motivo; (2) el motivo `merged` con la PR aún sin reflejarlo nunca
          # es expulsión — se sigue esperando y el timeout acota el caso
          # raro de que jamás llegue a MERGED; (3) cualquier otro motivo,
          # conocido (`failed_checks`, `merge_conflict`, `checks_timed_out`,
          # `manual`) o no, es EXPULSADA_DE_COLA: `reason` es un String libre
          # de GitHub, no un enum, y ante lo desconocido se prefiere un
          # rojo de más a un VERDE de más.
          releer_pr merge
          if [[ "$PR_ESTADO" == "MERGED" ]]; then
            SHA_FUSION="$PR_MERGE_SHA"
            log "fase merge: salió de la cola (motivo=\"$exp_motivo\") y la PR figura fusionada en $SHA_FUSION"
            return 0
          elif [[ "$exp_motivo" == "merged" ]]; then
            log "fase merge: la cola la despidió con motivo=merged pero la PR aún no figura fusionada — sigo esperando, no es una expulsión"
          else
            salir_expulsada "motivo=\"$exp_motivo\" en $exp_fecha"
          fi
        fi
      fi
      log "fase merge: la PR no está en la cola de fusión ahora mismo (ni auto-merge armado la mete sola: son mecanismos distintos)"
    else
      local cola_estado cola_sha cola_rollup
      IFS=$'\t' read -r cola_estado cola_sha cola_rollup <<<"$linea_cola"
      log "fase merge: en cola, estado=$cola_estado commit_sintetico=$cola_sha rollup=$cola_rollup"
      if [[ "$cola_estado" == "UNMERGEABLE" ]]; then
        log "fase merge: UNMERGEABLE puede ser congestión transitoria del lado de GitHub (ver memoria de sesión hydra-merge-queue-congestion-github-side) — sigo esperando, no lo trato como rojo inmediato"
      fi
    fi

    if tiempo_agotado; then
      salir_timeout merge "mergeStateStatus=$PR_MERGE_STATE cola=${linea_cola:-desconocida}"
    fi
    sleep "$INTERVALO_S"
  done
}

fase_merge

if [[ "$HASTA" == "merge" ]]; then
  salir_verde "PR #$PR fusionada en $SHA_FUSION"
fi

# =========================================================================
# FASE 3: run de "Desplegar" sobre el SHA de fusión, hasta que concluya
# "Desplegar a staging" (nunca espera la aprobación humana de producción).
# =========================================================================
fase_despliegue() {
  log "fase despliegue: buscando el run de 'Desplegar' para $SHA_FUSION"
  local fallos_lectura_jobs=0 fallos_lectura_log=0
  while true; do
    local linea_run
    linea_run="$(run_desplegar_para_sha_tsv "$SHA_FUSION")"
    if [[ -z "$linea_run" || "$linea_run" == "NINGUNO" ]]; then
      log "fase despliegue: aún no existe un run de 'Desplegar' para $SHA_FUSION"
    else
      local run_id run_status run_conclusion run_creado
      IFS=$'\t' read -r run_id run_status run_conclusion run_creado <<<"$linea_run"
      log "fase despliegue: run $run_id (status=$run_status conclusion=${run_conclusion:-<ninguna>})"

      # Se consultan los jobs SIEMPRE, aunque el run entero siga "in_progress":
      # "Desplegar a staging" puede haber concluido ya mientras el run global
      # sigue vivo esperando la aprobación humana de producción (Codex, P1,
      # 2026-09-17) — si solo se mirara tras `status==completed`, el modo por
      # defecto esperaría esa aprobación sin límite razonable.
      local jobs_ok=1
      local jobs_tsv
      if ! jobs_tsv="$(run_jobs_tsv "$run_id")"; then
        jobs_ok=0
      fi
      mapfile -t jobs <<<"$jobs_tsv"

      local job_staging_estado="" job_staging_conclusion="" detalle_jobs=""
      local j nombre estado conclusion
      for j in "${jobs[@]}"; do
        [[ -z "$j" ]] && continue
        IFS=$'\t' read -r nombre estado conclusion <<<"$j"
        detalle_jobs+="$nombre:$estado/${conclusion:-<pendiente>}; "
        if [[ "$nombre" == "Desplegar a staging" ]]; then
          job_staging_estado="$estado"
          job_staging_conclusion="$conclusion"
        fi
      done

      if [[ "$jobs_ok" -eq 0 || ${#jobs[@]} -eq 0 ]]; then
        # No se pudieron leer los jobs (fallo transitorio de `gh run view`).
        # NUNCA se infiere el resultado de staging desde la conclusión
        # agregada del run (Codex, P1, 2026-09-17): un run puede concluir
        # "success" con staging OMITIDO si el CI de main no fue verde, así
        # que ese atajo daría un VERDE sin despliegue real. Se trata como
        # fallo de lectura transitorio: reintentar, y si persiste, es el
        # propio timeout el que lo saca a la luz con el último estado.
        fallos_lectura_jobs=$((fallos_lectura_jobs + 1))
        log "fase despliegue: no se pudieron leer los jobs del run $run_id (intento $fallos_lectura_jobs) — reintentando, sin inferir nada de la conclusión agregada"
      elif [[ -n "$job_staging_estado" && "$job_staging_estado" == "completed" ]]; then
        fallos_lectura_jobs=0
        local obsoleto=1
        if [[ "$job_staging_conclusion" == "failure" ]]; then
          obsoleto=0
          run_es_obsoleto "$run_id" || obsoleto=$?
        fi
        if [[ "$obsoleto" -eq 2 ]]; then
          # Sin el log no se sabe si es OBSOLETO o ROJO: se reintenta y, si no
          # se puede leer, se sale INDETERMINADO, nunca con una clasificación.
          fallos_lectura_log=$((fallos_lectura_log + 1))
          log "fase despliegue: ERROR leyendo el log del run $run_id (gh run view --log-failed) — intento $fallos_lectura_log de $MAX_FALLOS_RELECTURA, sin clasificar el run"
          if [[ "$fallos_lectura_log" -ge "$MAX_FALLOS_RELECTURA" ]] || tiempo_agotado; then
            salir_indeterminado run_log_failed "fase=despliegue run=$run_id sha=$SHA_FUSION: 'Desplegar a staging' concluyó failure y no se pudo leer su log para saber si es OBSOLETO o ROJO"
          fi
        elif [[ "$obsoleto" -eq 0 ]]; then
          salir_obsoleto "run=$run_id sha=$SHA_FUSION: el run se descartó porque ya había un commit más nuevo en main o desplegado"
        elif [[ "$job_staging_conclusion" == "success" ]]; then
          salir_verde "PR #$PR desplegada a staging (run=$run_id, $detalle_jobs)"
        else
          salir_rojo "job 'Desplegar a staging' (run=$run_id) concluyó '$job_staging_conclusion' — $detalle_jobs"
        fi
      else
        fallos_lectura_jobs=0
        log "fase despliegue: 'Desplegar a staging' aún no concluye (job=${job_staging_estado:-<sin crear>}) — $detalle_jobs"
      fi
    fi

    if tiempo_agotado; then
      salir_timeout despliegue "sha=$SHA_FUSION ultimo_run=${linea_run:-ninguno}"
    fi
    sleep "$INTERVALO_S"
  done
}

fase_despliegue
