#!/bin/bash
# Mock de `gh` para scripts/esperar-ci.tests.sh — NO se instala ni se copia a
# ninguna ruta real de `gh`; el test lo antepone al PATH en un directorio
# temporal.
#
# Detecta el endpoint por los argumentos que esperar-ci.sh usa de verdad
# (confirmados en vivo el 2026-09-17, ver cabecera del test) y devuelve la
# fixture de la LLAMADA Nº N a ese endpoint, en $FIXTURE_DIR/<ENDPOINT>/N.txt
# — ya en la forma final (post --jq) que el `gh` real produciría, porque eso
# es lo único que esperar-ci.sh consume. Si se piden más llamadas de las que
# hay fixtures, repite la última (estado estable).
set -uo pipefail

: "${FIXTURE_DIR:?FIXTURE_DIR sin definir — este mock solo se usa desde el test}"
mkdir -p "$FIXTURE_DIR/.contadores"

siguiente() {
  local endpoint="$1"
  local contador_file="$FIXTURE_DIR/.contadores/$endpoint"
  local n=1
  if [[ -f "$contador_file" ]]; then
    n=$(( $(cat "$contador_file") + 1 ))
  fi
  echo "$n" > "$contador_file"

  local dir="$FIXTURE_DIR/$endpoint"
  local archivo="$dir/$n.txt"
  if [[ ! -f "$archivo" ]]; then
    archivo="$(ls "$dir"/*.txt 2>/dev/null | sort -t/ -k1 -V | tail -1)"
  fi
  if [[ -z "$archivo" || ! -f "$archivo" ]]; then
    echo "MOCK gh: no hay fixture para '$endpoint' (llamada nº $n) — args: $*" >&2
    return 1
  fi
  # Sentinela: una fixture cuya PRIMERA línea es exactamente "MOCK_ERROR"
  # simula que la llamada real a `gh` falló (403, rate limit, red) — nada en
  # stdout, exit distinto de cero. Sirve para probar que el guion real
  # DISTINGUE ese fallo de "la respuesta legítima está vacía".
  if [[ "$(head -n1 "$archivo")" == "MOCK_ERROR" ]]; then
    echo "MOCK gh: fallo simulado para '$endpoint' (llamada nº $n)" >&2
    return 1
  fi
  # Sentinela: primera línea "MOCK_PARCIAL_ERROR" -> escribe el resto de la
  # fixture en stdout y sale con error, como un `gh` que se corta a medias.
  # Sirve para probar que el guion no decide nada con una lectura incompleta.
  if [[ "$(head -n1 "$archivo")" == "MOCK_PARCIAL_ERROR" ]]; then
    tail -n +2 "$archivo"
    echo "MOCK gh: fallo simulado tras salida parcial para '$endpoint' (llamada nº $n)" >&2
    return 1
  fi
  cat "$archivo"
}

args=("$@")
todo="$*"

case "${args[0]:-}" in
  pr)
    case "${args[1]:-}" in
      view)   siguiente "PR_VIEW";   exit $? ;;
      checks) siguiente "PR_CHECKS"; exit $? ;;
    esac
    ;;
  api)
    case "${args[1]:-}" in
      graphql)
        if [[ "$todo" == *mergeQueueEntry* ]]; then
          siguiente "MERGE_QUEUE"; exit $?
        elif [[ "$todo" == *timelineItems* ]]; then
          siguiente "TIMELINE"; exit $?
        fi
        echo "MOCK gh: graphql no reconocido: $todo" >&2
        exit 1
        ;;
    esac
    # `gh api --paginate repos/…/rules/branches/main`: sin --paginate no se
    # reconoce, porque se perderían las reglas de la segunda página. La protección clásica
    # (`branches/main/protection`) no se simula a propósito: en el repositorio
    # real da 404, y aquí cae en "comando no reconocido" con error.
    if [[ "$todo" == "api --paginate repos/"*"/rules/branches/main "* ]]; then
      siguiente "REGLAS_MAIN"; exit $?
    fi
    # Runs sin terminar de un commit. Sin fixture, ninguno.
    if [[ "$todo" == "api repos/"*"/actions/runs?head_sha="*"&event=pull_request&per_page=100 "* ]]; then
      [[ -d "$FIXTURE_DIR/RUNS_SIN_TERMINAR" ]] || exit 0
      siguiente "RUNS_SIN_TERMINAR"; exit $?
    fi
    ;;
  run)
    case "${args[1]:-}" in
      list) siguiente "RUN_LIST"; exit $? ;;
      view)
        if [[ "$todo" == *--log-failed* ]]; then
          siguiente "RUN_LOG_FAILED"; exit $?
        else
          siguiente "RUN_VIEW_JOBS"; exit $?
        fi
        ;;
    esac
    ;;
  repo)
    if [[ "${args[1]:-}" == "view" ]]; then
      echo "Owner/repo-de-prueba"
      exit 0
    fi
    ;;
esac

echo "MOCK gh: comando no reconocido: $todo" >&2
exit 1
