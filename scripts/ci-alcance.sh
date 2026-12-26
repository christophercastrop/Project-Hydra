#!/bin/bash
# Alcance del CI: decide si los jobs PESADOS de .github/workflows/ci.yml
# (integración, E2E y k6) tienen que correr en este run o si ya corrieron, o
# van a correr, en el grupo de fusión.
#
# POR QUÉ EXISTE. Medido sobre tres días (2026-10-06 a 2026-10-09, 338 runs):
# cada PR fusionada ejecutaba el CI entero TRES veces —en la PR, en el grupo de
# la cola de fusión y en el `push` a main— y las dos últimas sobre el mismo
# commit (77 de 78 SHA de `push` coincidían con el de un run `merge_group`
# verde: la cola avanza main por fast-forward al commit del grupo). 314 minutos
# de runner por PR, y 55 de 78 CI de `push` cancelados por la fusión siguiente
# antes de poder desplegar a staging.
#
# REGLA. La puerta es el grupo de fusión: ahí corre TODO, siempre, y este
# guion ni se consulta (los jobs pesados lo deciden por `github.event_name` en
# su propio `if:`). Fuera de él:
#
#   push          Se saltan los pesados SOLO si la API confirma un run de
#                 ESTE workflow, en ESTE repositorio, de evento `merge_group`,
#                 terminado en `success` y con el mismo SHA que se acaba de
#                 empujar. Un push directo o un revert manual no lo tienen:
#                 corre todo.
#                 SIN cola de fusión (2026-12-24): se saltan integración y E2E
#                 SOLO si la CI de una PR ya los pasó sobre un árbol de ficheros
#                 IDÉNTICO al que acaba de llegar a main. k6 corre siempre. Ver
#                 alcance_push_sin_cola.
#   pull_request  SIN cola de fusión (COLA_DE_FUSION distinto de `true`):
#                 integración y E2E corren, salvo si TODOS los ficheros son
#                 tests de arquitectura o bUnit (no entran en esas dos suites
#                 ni en el trinquete del núcleo); k6 solo con la etiqueta o si cambia la
#                 infraestructura. Sin grupo de fusión que lo pruebe después,
#                 saltar más dejaría fusionar sin integración ni E2E. Es el
#                 caso del repositorio personal (2026-11-30): una cuenta Free
#                 no tiene cola de fusión. Ver alcance_pr_sin_cola.
#                 CON cola (COLA_DE_FUSION=true): integración y E2E corren si el
#                 diff toca las rutas de abajo o si la PR lleva la etiqueta
#                 `CI: completo`. k6 solo con la etiqueta o si cambia la propia
#                 infraestructura de CI.
#                 Con la PR en borrador nada de esto corre todavía, diga lo que
#                 diga este guion (ver BORRADOR en ci.yml).
#   otro evento   Todo.
#
# FALLO CERRADO = CORRER. Cada salida es `true` salvo que este guion pueda
# demostrar que no hace falta. Un error de `gh`, una respuesta vacía, una lista
# de ficheros que no se pudo leer o un valor inesperado dejan las tres salidas
# en `true`. Lo contrario —saltar por no haber podido preguntar— convertiría un
# fallo de red en un check obligatorio omitido, que GitHub da por aprobado.
#
# RIESGO RETIRADO (2026-10-25). Hasta esa fecha src/CaeManager.Web/ y
# src/CaeManager.Application/ no activaban E2E ni integración, para ahorrar
# minutos en las PR de pantallas. Esas PR veían sus E2E o su integración por
# primera vez en la cola, y la cola, con varias construcciones especulativas,
# hacía caer también a las PR que iban detrás: la tasa de fallos de
# `merge_group` subió del 4 % (semanas del 21-09 y del 28-09) al 34 % (semana
# del 19-10), con los E2E en 98 de 190 runs fallidos. Ejemplos: #1598 (solo
# Application) cayó 8 veces en la cola por un test de integración que no
# corrió en su PR. Los minutos de Actions no cuestan en un repositorio
# público; el recurso escaso es el reloj de la cola. Ahora Web y Application
# activan E2E, y Application y Domain activan integración. Además,
# etiquetar-fallo-cola.yml pone «CI: completo» a la PR de un grupo que falla.
#
# RIESGO QUE SIGUE DECLARADO. Un cambio solo en src/CaeManager.Web/ (Program.cs,
# registro de DI, endpoints, middleware) sin nombre sensible en la ruta no
# activa integración, aunque CaeManager.IntegrationTests referencia Web y la
# arranca con WebApplicationFactory. Si vuelve a aparecer en la cola, se añade
# Web a re_integracion.
#
# Entradas: el checkout de GITHUB_SHA como directorio actual (solo en push sin
# cola) y, del entorno, EVENTO, GITHUB_REPOSITORY, GITHUB_SHA, PR_NUMERO (solo en
# pull_request), COLA_DE_FUSION (`true` solo si main tiene cola de fusión con
# este workflow en `merge_group`; cualquier otro valor, o vacío, es «no hay
# cola»), GITHUB_RUN_ATTEMPT (solo un `1` permite dar por probado el árbol en un
# push a main), GH_TOKEN (lo usa `gh`). Salidas: `integracion`, `e2e` y
# `carga`, `true` o `false`, en $GITHUB_OUTPUT y en la salida estándar.
# Sin `jq`: todo el filtrado usa el `--jq` integrado de `gh`.
set -uo pipefail

ETIQUETA_COMPLETO="CI: completo"
WORKFLOW_FICHERO="ci.yml"
WORKFLOW_RUTA=".github/workflows/ci.yml"
# La API de ficheros de una PR devuelve como mucho 3000: a partir de ahí la
# lista llega truncada y una ruta sensible podría quedar fuera.
MAX_FICHEROS_API=3000
INTENTOS_PUSH=3
# Solo los tests lo ponen a 0.
ESPERA_PUSH_S="${CI_ALCANCE_ESPERA_PUSH_S:-15}"

EVENTO="${EVENTO:-}"
REPO="${GITHUB_REPOSITORY:-}"
SHA="${GITHUB_SHA:-}"
PR_NUMERO="${PR_NUMERO:-}"
COLA_DE_FUSION="${COLA_DE_FUSION:-}"

integracion=true
e2e=true
carga=true
motivo=""

emitir() {
  echo "Alcance del CI — evento: ${EVENTO:-<vacío>} — $motivo"
  echo "integracion=$integracion"
  echo "e2e=$e2e"
  echo "carga=$carga"
  if [[ -n "${GITHUB_OUTPUT:-}" ]]; then
    {
      echo "integracion=$integracion"
      echo "e2e=$e2e"
      echo "carga=$carga"
    } >> "$GITHUB_OUTPUT"
  fi
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    {
      echo "### Alcance del CI"
      echo ""
      echo "Evento \`${EVENTO:-?}\`: integración=\`$integracion\`, E2E=\`$e2e\`, carga=\`$carga\`."
      echo ""
      echo "$motivo"
    } >> "$GITHUB_STEP_SUMMARY"
  fi
  exit 0
}

todo() {
  integracion=true; e2e=true; carga=true
  motivo="$1"
  emitir
}

# --- push: ¿este SHA ya lo probó la cola de fusión? --------------------------
alcance_push() {
  if [[ -z "$REPO" || -z "$SHA" ]]; then
    todo "sin repositorio o sin SHA: corre todo."
  fi
  local runs intento ultimo_error=""
  local sha_run evento concl ruta repo repo_cabeza
  # La cola fusiona en cuanto el run del grupo termina, y el `push` nace
  # segundos después (medido: 13 s y 34 s de margen). Si la API todavía no
  # lista ese run como terminado, se reintenta un par de veces antes de
  # rendirse: rendirse es «corre todo», que es seguro pero tira el ahorro.
  for (( intento = 1; intento <= INTENTOS_PUSH; intento++ )); do
    # El filtro de la consulta acota; la decisión NO se fía de él: cada campo
    # se vuelve a comprobar abajo, línea a línea. Separador `|` y no tabulador:
    # con IFS de espacio en blanco `read` colapsa los campos vacíos y los
    # desplaza; con `|` un campo vacío sigue siendo un campo.
    if runs="$(gh api "repos/$REPO/actions/workflows/$WORKFLOW_FICHERO/runs?head_sha=$SHA&event=merge_group&status=success&per_page=20" \
        --jq '.workflow_runs[] | [.head_sha, .event, .conclusion, .path, .repository.full_name, .head_repository.full_name] | map(. // "") | join("|")')"; then
      ultimo_error=""
      while IFS='|' read -r sha_run evento concl ruta repo repo_cabeza; do
        [[ -z "$sha_run" ]] && continue
        if [[ "$sha_run" == "$SHA" && "$evento" == "merge_group" && "$concl" == "success" \
              && "$ruta" == "$WORKFLOW_RUTA" && "$repo" == "$REPO" && "$repo_cabeza" == "$REPO" ]]; then
          integracion=false; e2e=false; carga=false
          motivo="el commit $SHA ya pasó el CI completo en el grupo de fusión: los jobs pesados no se repiten."
          emitir
        fi
      done <<< "$runs"
    else
      ultimo_error=1
    fi
    if (( intento < INTENTOS_PUSH )); then sleep "$ESPERA_PUSH_S"; fi
  done
  if [[ -n "$ultimo_error" ]]; then
    todo "no se pudo consultar los runs del grupo de fusión: corre todo."
  fi
  todo "ningún run del grupo de fusión en verde para $SHA (push directo, revert o commit ajeno a la cola): corre todo."
}

# Sin cola de fusión: ¿la CI de una PR ya probó exactamente estos ficheros?
#
# La CI de una PR no prueba su rama: prueba la fusión de la rama con main. Si
# main no avanzó entre ese run y la fusión, el commit que llega a main tiene el
# mismo árbol de git, byte a byte: repetir integración y E2E prueba el mismo
# código. Solo podría cambiar lo que no está en el árbol (la fecha, un paquete de
# apt), y por eso la prueba caduca a las 72 h de crearse el run. Medido del
# 2026-12-02 al 2026-12-24: 124 de 451 fusiones, y la mitad de los runs de main que llegaban a terminar. Si main avanzó, el
# árbol es otro, nadie ha probado esa combinación y corre todo, como antes.
#
# La prueba es el artefacto `arbol-probado-<sha del árbol>` que «Build, format y
# tests» publica al final de un run de PR en el que integración y E2E se
# ejecutaron de verdad. Aquí no se cree al nombre: el run que lo publicó tiene
# que ser de este repositorio (no de un fork), de ci.yml, de pull_request y haber
# terminado entero en verde.
MAX_ANTIGUEDAD_ARBOL_S=$((72 * 3600))
alcance_push_sin_cola() {
  if [[ -z "$REPO" || -z "$SHA" ]]; then
    todo "sin repositorio o sin SHA: corre todo."
  fi
  local cabeza arbol artefactos nombre caducado creado creado_s id_run repo_run repo_cabeza_run datos
  local evento estado concl ruta repo repo_cabeza
  # Relanzar un run rojo de main tiene que repetir lo que falló, no taparlo con
  # la prueba de la PR. Vale para «Re-run all jobs». Con «Re-run failed jobs» este
  # job no se repite si acabó en verde: lo que se saltó sigue saltado, y no pudo
  # ser lo que falló.
  if [[ "${GITHUB_RUN_ATTEMPT:-}" != "1" ]]; then
    todo "no es el primer intento de este run (o no se sabe): corre todo."
  fi
  if ! cabeza="$(git rev-parse HEAD)" || [[ "$cabeza" != "$SHA" ]]; then
    todo "el checkout no está en $SHA: corre todo."
  fi
  if ! arbol="$(git rev-parse 'HEAD^{tree}')" || [[ ! "$arbol" =~ ^[0-9a-f]{40}$ ]]; then
    todo "no se pudo leer el árbol de $SHA: corre todo."
  fi
  if ! artefactos="$(gh api "repos/$REPO/actions/artifacts?name=arbol-probado-$arbol&per_page=100" \
      --jq '.artifacts[] | [.name, (.expired | tostring), .workflow_run.id, .workflow_run.repository_id, .workflow_run.head_repository_id] | map(. // "") | join("|")')"; then
    todo "no se pudieron consultar los árboles probados: corre todo."
  fi
  while IFS='|' read -r nombre caducado id_run repo_run repo_cabeza_run; do
    [[ "$nombre" == "arbol-probado-$arbol" && "$caducado" == "false" && "$id_run" =~ ^[0-9]+$ ]] || continue
    [[ -n "$repo_run" && "$repo_run" == "$repo_cabeza_run" ]] || continue
    if ! datos="$(gh api "repos/$REPO/actions/runs/$id_run" \
        --jq '[.created_at, .event, .status, .conclusion, .path, .repository.full_name, .head_repository.full_name] | map(. // "") | join("|")')"; then
      continue
    fi
    IFS='|' read -r creado evento estado concl ruta repo repo_cabeza <<< "$datos"
    # La fecha es la del run, que un rerun no cambia; la del artefacto se
    # renovaría al relanzar solo el agregador. `date -d ""` devuelve hoy a
    # medianoche: sin fecha no hay prueba.
    [[ -n "$creado" ]] && creado_s="$(date -d "$creado" +%s 2>/dev/null)" || continue
    (( $(date +%s) - creado_s <= MAX_ANTIGUEDAD_ARBOL_S )) || continue
    if [[ "$evento" == "pull_request" && "$estado" == "completed" && "$concl" == "success" \
          && "$ruta" == "$WORKFLOW_RUTA" && "$repo" == "$REPO" && "$repo_cabeza" == "$REPO" ]]; then
      integracion=false; e2e=false; carga=true
      motivo="la CI de la PR ya pasó integración y E2E sobre este mismo árbol ($arbol, run $id_run): no se repiten. k6 corre."
      emitir
    fi
  done <<< "$artefactos"
  todo "ninguna CI de PR en verde sobre el árbol $arbol (main avanzó antes de fusionar, o es un push directo): corre todo."
}

# --- pull_request: rutas del diff y etiqueta ---------------------------------
# Infraestructura del propio CI y del despliegue, y lo que cambia la
# compilación o las dependencias de TODOS los proyectos (un salto de versión
# de Npgsql o de EF en un .csproj no toca ninguna ruta «de integración» y
# rompe la integración igual): activa los tres.
RE_INFRA='^(\.github/(workflows|actions)/|deploy/|\.config/)|(^|/)(Dockerfile[^/]*|docker-[^/]*|Directory\.[^/]*|global\.json|packages\.lock\.json|[^/]*\.(csproj|props|targets|slnx?))$'

# Lee las etiquetas y la lista de ficheros de la PR y deja la lista en
# `ficheros`. Cualquier duda (no se pueden leer, lista vacía, truncada) sale
# por `todo`; la etiqueta «CI: completo» también.
leer_pr() {
  if [[ -z "$REPO" || ! "$PR_NUMERO" =~ ^[0-9]+$ ]]; then
    todo "sin repositorio o sin número de PR: corre todo."
  fi
  local etiquetas
  # Las etiquetas se leen en vivo, no del payload del evento: así basta poner
  # la etiqueta y relanzar el run, sin añadir `labeled` a los disparadores del
  # workflow (despertaría todo el CI con cada etiqueta de gobernanza).
  if ! etiquetas="$(gh api "repos/$REPO/issues/$PR_NUMERO/labels?per_page=100" --jq '.[].name')"; then
    todo "no se pudieron leer las etiquetas de la PR: corre todo."
  fi
  # Línea exacta comparada en Bash, sin `grep <<<`: si Bash no pudiera crear el
  # fichero temporal del here-string, grep no correría y su 1 se leería como
  # «sin la etiqueta», y la PR correría con menos jobs de los pedidos.
  if [[ $'\n'"$etiquetas"$'\n' == *$'\n'"$ETIQUETA_COMPLETO"$'\n'* ]]; then
    todo "la PR lleva la etiqueta «$ETIQUETA_COMPLETO»: corre todo."
  fi
  if ! ficheros="$(gh api --paginate "repos/$REPO/pulls/$PR_NUMERO/files?per_page=100" \
      --jq '.[] | .filename, (.previous_filename // empty)')"; then
    todo "no se pudo leer la lista de ficheros de la PR: corre todo."
  fi
  if [[ -z "${ficheros//[$'\n\r\t ']/}" ]]; then
    todo "la lista de ficheros de la PR llegó vacía: corre todo."
  fi

  # Contadas con grep -c (lee la entrada entera) tras un printf, sin `<<<`: si la
  # cuenta no sale, no se sabe si la API truncó la lista y corre todo.
  local n_ficheros
  if ! n_ficheros="$(printf '%s\n' "$ficheros" | grep -c .)" || [[ ! "$n_ficheros" =~ ^[0-9]+$ ]]; then
    todo "no se pudo contar la lista de ficheros de la PR: corre todo."
  fi
  if (( n_ficheros >= MAX_FICHEROS_API )); then
    todo "la PR toca $MAX_FICHEROS_API ficheros o más y la API trunca la lista: corre todo."
  fi
}

# Con cola de fusión: lo que el grupo de fusión probará de todas formas puede
# saltarse en la PR.
alcance_pr() {
  local ficheros=""
  leer_pr
  local re_infra="$RE_INFRA"
  # Integración: lo que toca base de datos, RLS, migraciones, guiones y
  # autorización. Los directorios de tests entran porque los 6 rojos propios
  # de integración medidos en PR tocaban tests/CaeManager.IntegrationTests/.
  # Application y Domain entran desde 2026-10-25: los comandos, consultas e
  # invariantes que prueba la integración viven ahí (ver RIESGO RETIRADO).
  # GuardaClusterDePruebas.cs vive en E2ETests pero IntegrationTests la compila
  # por enlace (guarda del bootstrap de clúster): un cambio en ella es también
  # un cambio de la suite de integración.
  local re_integracion='^(tests/CaeManager\.IntegrationTests/|tests/CaeManager\.E2ETests/GuardaClusterDePruebas\.cs$|src/CaeManager\.(Infrastructure|Migrations\.PostgreSQL|Application|Domain)/|scripts/)'
  local re_nombre='autoriz|authoriz|alcance|permis|rls|tenant'
  # E2E: los tests E2E y lo que ejercitan de verdad, las pantallas (Web) y los
  # casos de uso que esas pantallas invocan (Application).
  local re_e2e='^(tests/CaeManager\.E2ETests/|src/CaeManager\.(Web|Application)/)'

  integracion=false; e2e=false; carga=false
  local porque_integracion="" porque_e2e="" f
  while IFS= read -r f; do
    f="${f%$'\r'}"
    [[ -z "$f" ]] && continue
    if [[ "$f" =~ $re_infra ]]; then
      integracion=true; e2e=true; carga=true
      porque_integracion="${porque_integracion:-$f}"; porque_e2e="${porque_e2e:-$f}"
      continue
    fi
    if [[ "$f" =~ $re_integracion ]] || [[ "${f,,}" =~ $re_nombre ]]; then
      integracion=true; porque_integracion="${porque_integracion:-$f}"
    fi
    if [[ "$f" =~ $re_e2e ]]; then
      e2e=true; porque_e2e="${porque_e2e:-$f}"
    fi
  # `printf` del propio Bash por process substitution, no `<<<`: si el fichero
  # temporal del here-string no se creara, el bucle no correría, ningún fichero
  # activaría nada y la PR saldría con el alcance mínimo.
  done < <(printf '%s\n' "$ficheros")

  # Solo se llega aquí con COLA_DE_FUSION=true: el grupo de fusión corre todo.
  local txt_i="no corre en la PR; lo prueba el grupo de fusión" txt_e="no corre en la PR; lo prueba el grupo de fusión"
  [[ -n "$porque_integracion" ]] && txt_i="corre por «$porque_integracion»"
  [[ -n "$porque_e2e" ]] && txt_e="corre por «$porque_e2e»"
  motivo="PR #$PR_NUMERO — integración: $txt_i; E2E: $txt_e. Etiqueta «$ETIQUETA_COMPLETO» para forzarlo todo."
  emitir
}

# Sin cola de fusión (2026-12-02): ningún grupo probará la PR después, así que
# integración y E2E corren en la PR salvo en el único caso en que su resultado
# no puede depender de ella: TODOS sus ficheros son tests de arquitectura o
# bUnit (tests/CaeManager.Architecture.Tests, tests/CaeManager.Web.Tests), que
# ni CaeManager.IntegrationTests ni CaeManager.E2ETests compilan, enlazan ni
# leen (medido: ninguno de los dos los referencia). Un .csproj o un
# packages.lock.json de esos proyectos cae en RE_INFRA y corre todo. Lo que
# la PR sí cambia (esos tests) lo ejecuta «Compilación y tests unitarios»
# (bUnit incluido), que no depende del alcance, y el `push` a main vuelve a
# correrlo todo sobre el commit fusionado, salvo que una PR ya probara ese
# mismo árbol.
#
# Domain.Tests y Application.Tests NO entran, aunque tampoco los compilen las
# suites pesadas: su cobertura se suma a la de integración en el trinquete del
# núcleo de «Build, format y tests», que se salta cuando se salta la
# integración. Una PR que borrara tests de Application bajaría el núcleo sin
# que ningún trinquete la parase antes de fusionar. Arquitectura no recoge
# cobertura, y la de bUnit solo alimenta el trinquete de la Web, que no
# depende del alcance.
#
# k6 («Prueba de carga base») no es obligatorio ni bloquea (continue-on-error,
# fuera de «Build, format y tests»): en la PR corre solo con la etiqueta o si
# cambia la infraestructura (RE_INFRA), igual que con cola. Sigue corriendo
# en cada `push` a main.
alcance_pr_sin_cola() {
  local ficheros=""
  leer_pr
  local re_solo_unitarios='^tests/CaeManager\.(Architecture|Web)\.Tests/'
  integracion=false; e2e=false; carga=false
  local porque_pesados="" porque_carga="" f
  while IFS= read -r f; do
    f="${f%$'\r'}"
    [[ -z "$f" ]] && continue
    if [[ "$f" =~ $RE_INFRA ]]; then
      carga=true; porque_carga="${porque_carga:-$f}"
      integracion=true; e2e=true; porque_pesados="${porque_pesados:-$f}"
      continue
    fi
    if [[ ! "$f" =~ $re_solo_unitarios ]]; then
      integracion=true; e2e=true; porque_pesados="${porque_pesados:-$f}"
    fi
  done < <(printf '%s\n' "$ficheros")

  local txt_p="no corren: la PR solo toca tests de arquitectura o bUnit" txt_c="no corre en la PR (no obligatoria; corre en main)"
  [[ -n "$porque_pesados" ]] && txt_p="corren por «$porque_pesados»"
  [[ -n "$porque_carga" ]] && txt_c="corre por «$porque_carga»"
  motivo="PR #$PR_NUMERO sin cola de fusión — integración y E2E: $txt_p; k6: $txt_c. Etiqueta «$ETIQUETA_COMPLETO» para forzarlo todo. En borrador no corre nada de esto hasta marcarla como lista."
  emitir
}

case "$EVENTO" in
  merge_group)  todo "grupo de fusión: corre todo, siempre." ;;
  push)
    if [[ "$COLA_DE_FUSION" == "true" ]]; then
      alcance_push
    else
      alcance_push_sin_cola
    fi ;;
  pull_request)
    if [[ "$COLA_DE_FUSION" == "true" ]]; then
      alcance_pr
    else
      alcance_pr_sin_cola
    fi ;;
  *)            todo "evento no previsto: corre todo." ;;
esac
