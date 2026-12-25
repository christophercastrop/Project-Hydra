#!/bin/bash
# Tests de scripts/ci-exigir-dependencias.sh: recorre la tabla de verdad del
# agregador «Build, format y tests», y comprueba que ci.yml lo usa como el
# guion supone.
#
# Barridos:
#   1. Integración: producto completo de evento × resultado de integración ×
#      resultado de `alcance` × salida `integracion` de alcance, con el resto
#      en success (4 × 5 × 5 × 3 = 300 combinaciones).
#   2. E2E: el mismo producto para el resultado de E2E y la salida `e2e`.
#   3. Compilación, formato y arneses en cada valor distinto de success, en dos
#      contextos que por lo demás darían verde.
#   3c. PR en borrador: rojo en los dos modos, con todo lo demás en verde o saltado.
#   4. Modo SOLO_E2E (el del agregador «Tests E2E (Playwright)»): el mismo
#      producto para el resultado de los bloques, sin ninguna otra entrada.
#
# El oráculo NO reutiliza el guion: enumera las únicas combinaciones que valen
# y da todo lo demás por rojo. Los casos con nombre del final son los que la
# revisión debe poder leer sin ejecutar nada.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="$SCRIPT_DIR/ci-exigir-dependencias.sh"
CI_YML="${CI_YML:-$SCRIPT_DIR/../.github/workflows/ci.yml}"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

PRUEBAS=0
FALLOS=0

# correr EVENTO COMPILACION FORMATO EXTENSION INTEGRACION E2E ALCANCE ALC_INT ALC_E2E
# deja CODIGO, E_INT y E_E2E (valores de las salidas; vacíos si no las emitió)
# El proxy de borde (R_BORDE) va en success salvo que se fije R_BORDE_PRUEBA
# (con `-` y no `:-`: un R_BORDE_PRUEBA vacío prueba el resultado vacío).
correr() {
  : > "$TMP/out"
  R_BORDE="${R_BORDE_PRUEBA-success}" \
  EVENTO="$1" R_COMPILACION="$2" R_FORMATO="$3" R_EXTENSION="$4" R_INTEGRACION="$5" R_E2E="$6" \
    R_ALCANCE="$7" ALCANCE_INTEGRACION="$8" ALCANCE_E2E="$9" GITHUB_OUTPUT="$TMP/out" \
    bash "$SCRIPT" > "$TMP/stdout" 2>&1
  CODIGO=$?
  E_INT=""; E_E2E=""
  local linea
  while IFS= read -r linea; do
    case "$linea" in
      integracion=*) E_INT="${linea#integracion=}" ;;
      e2e=*)         E_E2E="${linea#e2e=}" ;;
    esac
  done < "$TMP/out"
}

# esperado EVENTO RESULTADO ALCANCE SALIDA -> deja ESP en ejecutada|saltada|rojo
esperado() {
  ESP=rojo
  [[ -z "$1" ]] && return
  if [[ "$2" == "success" ]]; then ESP=ejecutada; return; fi
  if [[ "$1" != "merge_group" && "$2" == "skipped" && "$3" == "success" && "$4" == "false" ]]; then ESP=saltada; fi
}

# comprobar DESCRIPCION ESPERADO_INT ESPERADO_E2E   (rojo en cualquiera = rojo)
comprobar() {
  local desc="$1" esp_int="$2" esp_e2e="$3"
  PRUEBAS=$((PRUEBAS + 1))
  local esp="$esp_int $esp_e2e" obtenido="rojo"
  [[ "$esp_int" == rojo || "$esp_e2e" == rojo ]] && esp="rojo"
  [[ "$CODIGO" == 0 ]] && obtenido="$E_INT $E_E2E"
  # Un rojo no puede dejar escrita la salida: un paso posterior la leería.
  if [[ "$CODIGO" != 0 && -n "$E_INT$E_E2E" ]]; then obtenido="rojo-con-salida"; fi
  if [[ "$obtenido" != "$esp" ]]; then
    FALLOS=$((FALLOS + 1))
    echo "FALLO: $desc — esperado '$esp', obtenido '$obtenido' (código $CODIGO)" >&2
    return 1
  fi
}

RESULTADOS=(success failure cancelled skipped "")
EVENTOS=(merge_group pull_request push "")
SALIDAS=(true false "")

echo "=== Barrido 1: evento × integración × alcance × salida de alcance (E2E en success) ==="
for ev in "${EVENTOS[@]}"; do
  for res in "${RESULTADOS[@]}"; do
    for alc in "${RESULTADOS[@]}"; do
      for sal in "${SALIDAS[@]}"; do
        correr "$ev" success success success "$res" success "$alc" "$sal" true
        esperado "$ev" "$res" "$alc" "$sal"; esp_int="$ESP"
        esp_e2e=ejecutada; [[ -z "$ev" ]] && esp_e2e=rojo
        comprobar "evento='$ev' integracion='$res' alcance='$alc' salida='$sal'" "$esp_int" "$esp_e2e"
      done
    done
  done
done

echo "=== Barrido 2: evento × E2E × alcance × salida de alcance (integración en success) ==="
for ev in "${EVENTOS[@]}"; do
  for res in "${RESULTADOS[@]}"; do
    for alc in "${RESULTADOS[@]}"; do
      for sal in "${SALIDAS[@]}"; do
        correr "$ev" success success success success "$res" "$alc" true "$sal"
        esperado "$ev" "$res" "$alc" "$sal"; esp_e2e="$ESP"
        esp_int=ejecutada; [[ -z "$ev" ]] && esp_int=rojo
        comprobar "evento='$ev' e2e='$res' alcance='$alc' salida='$sal'" "$esp_int" "$esp_e2e"
      done
    done
  done
done
echo "Barridos 1 y 2: $PRUEBAS combinaciones"

echo "=== Barrido 3: compilación, formato y arneses solo valen en success ==="
for malo in failure cancelled skipped ""; do
  for pos in 2 3 4; do
    for contexto in "merge_group success success success true true" "pull_request skipped skipped success false false"; do
      read -r ev int e2e alc alc_int alc_e2e <<< "$contexto"
      args=("$ev" success success success "$int" "$e2e" "$alc" "$alc_int" "$alc_e2e")
      args[$((pos - 1))]="$malo"
      correr "${args[@]}"
      comprobar "dependencia nº $pos en '$malo' ($contexto)" rojo rojo
    done
  done
done

echo "=== Barrido 3b: el proxy de borde solo vale en success ==="
for malo in failure cancelled skipped ""; do
  for contexto in "merge_group success success success true true" "pull_request skipped skipped success false false" "push success success success true true"; do
    read -r ev int e2e alc alc_int alc_e2e <<< "$contexto"
    R_BORDE_PRUEBA="$malo" correr "$ev" success success success "$int" "$e2e" "$alc" "$alc_int" "$alc_e2e"
    comprobar "proxy de borde en '$malo' ($contexto)" rojo rojo
  done
done
# Y en success no estorba: el mismo contexto de PR ligera sigue en saltada/saltada.
R_BORDE_PRUEBA=success correr pull_request success success success skipped skipped success false false
comprobar "proxy de borde en success con pesados saltados por alcance" saltada saltada

echo "=== Barrido 3c: en borrador, rojo siempre ==="
for contexto in "success success success true true" "skipped skipped success false false"; do
  read -r int e2e alc alc_int alc_e2e <<< "$contexto"
  BORRADOR=true correr pull_request success success success "$int" "$e2e" "$alc" "$alc_int" "$alc_e2e"
  comprobar "PR en borrador ($contexto)" rojo rojo
  BORRADOR=true SOLO_E2E=1 correr pull_request success success success "$int" "$e2e" "$alc" "$alc_int" "$alc_e2e"
  comprobar "PR en borrador, modo SOLO_E2E ($contexto)" rojo rojo
done
BORRADOR=false correr pull_request success success success success success success true true
comprobar "PR lista para revisar con todo en verde" ejecutada ejecutada

echo "=== Barrido 4: modo SOLO_E2E (agregador de los bloques de E2E): evento × bloques × alcance × salida ==="
# En este modo solo cuenta R_E2E: compilación, formato, arneses e integración
# van vacíos a propósito, para fijar que no se miran.
for ev in "${EVENTOS[@]}"; do
  for res in "${RESULTADOS[@]}"; do
    for alc in "${RESULTADOS[@]}"; do
      for sal in "${SALIDAS[@]}"; do
        : > "$TMP/out"
        SOLO_E2E=1 EVENTO="$ev" R_COMPILACION="" R_FORMATO="" R_EXTENSION="" R_BORDE="" R_INTEGRACION="" R_E2E="$res"           R_ALCANCE="$alc" ALCANCE_INTEGRACION="" ALCANCE_E2E="$sal" GITHUB_OUTPUT="$TMP/out"           bash "$SCRIPT" > "$TMP/stdout" 2>&1
        CODIGO=$?
        esperado "$ev" "$res" "$alc" "$sal"
        PRUEBAS=$((PRUEBAS + 1))
        obtenido="rojo"
        [[ "$CODIGO" == 0 ]] && obtenido="$(tr -d '' < "$TMP/out")"
        [[ "$CODIGO" != 0 && -s "$TMP/out" ]] && obtenido="rojo-con-salida"
        quiero="rojo"; [[ "$ESP" != rojo ]] && quiero="e2e=$ESP"
        if [[ "$obtenido" != "$quiero" ]]; then
          FALLOS=$((FALLOS + 1))
          echo "FALLO: SOLO_E2E evento='$ev' bloques='$res' alcance='$alc' salida='$sal' — esperado '$quiero', obtenido '$obtenido' (código $CODIGO)" >&2
        fi
      done
    done
  done
done

echo "=== Casos con nombre ==="
# caso DESCRIPCION ESP_INT ESP_E2E  EVENTO COMP FORM EXT INT E2E ALCANCE ALC_INT ALC_E2E
caso() {
  local desc="$1" esp_int="$2" esp_e2e="$3"; shift 3
  correr "$@"
  comprobar "$desc" "$esp_int" "$esp_e2e" && echo "OK: $desc -> $esp_int / $esp_e2e"
}
V=success
caso "grupo de fusión, todo en verde"                              ejecutada ejecutada merge_group  $V $V $V success   success   success true  true
caso "grupo de fusión, integración saltada aunque alcance diga false" rojo   ejecutada merge_group  $V $V $V skipped   success   success false true
caso "grupo de fusión, E2E saltados aunque alcance diga false"     ejecutada rojo      merge_group  $V $V $V success   skipped   success true  false
caso "grupo de fusión, integración cancelada"                      rojo      ejecutada merge_group  $V $V $V cancelled success   success true  true
caso "grupo de fusión, E2E cancelados"                             ejecutada rojo      merge_group  $V $V $V success   cancelled success true  true
caso "grupo de fusión, integración fallida"                        rojo      ejecutada merge_group  $V $V $V failure   success   success true  true
caso "grupo de fusión, alcance fallido pero pesados en verde"      ejecutada ejecutada merge_group  $V $V $V success   success   failure ""    ""
caso "PR ligera: integración y E2E saltados por alcance"           saltada   saltada   pull_request $V $V $V skipped   skipped   success false false
caso "PR que toca tests E2E: integración saltada, E2E en verde"    saltada   ejecutada pull_request $V $V $V skipped   success   success false true
caso "PR con ruta sensible o etiqueta: todo en verde"              ejecutada ejecutada pull_request $V $V $V success   success   success true  true
caso "PR: integración saltada pero alcance dijo true"              rojo      saltada   pull_request $V $V $V skipped   skipped   success true  false
caso "PR: E2E saltados pero alcance dijo true"                     saltada   rojo      pull_request $V $V $V skipped   skipped   success false true
caso "PR: pesados saltados y alcance falló"                        rojo      rojo      pull_request $V $V $V skipped   skipped   failure false false
caso "PR: pesados saltados y alcance sin salida"                   rojo      rojo      pull_request $V $V $V skipped   skipped   success ""    ""
caso "PR: integración cancelada con alcance false"                 rojo      saltada   pull_request $V $V $V cancelled skipped   success false false
caso "PR: E2E fallidos"                                            ejecutada rojo      pull_request $V $V $V success   failure   success true  true
caso "push verificado por la cola: pesados saltados"               saltada   saltada   push         $V $V $V skipped   skipped   success false false
caso "push no verificable: todo en verde"                          ejecutada ejecutada push         $V $V $V success   success   success true  true
caso "push: integración fallida"                                   rojo      ejecutada push         $V $V $V failure   success   success true  true
caso "evento vacío"                                                rojo      rojo      ""           $V $V $V success   success   success true  true

echo "=== Contrato con ci.yml ==="
# El guion no sirve de nada si el workflow deja de llamarlo como él supone.
# Estas comprobaciones leen el fichero real; no validan la semántica de GitHub
# Actions, solo que las piezas de las que depende la regla siguen escritas.
contrato() {
  local desc="$1" esperado="$2" obtenido="$3"
  PRUEBAS=$((PRUEBAS + 1))
  if [[ "$obtenido" == "$esperado" ]]; then
    echo "OK: $desc"
  else
    FALLOS=$((FALLOS + 1)); echo "FALLO: $desc — esperado $esperado, obtenido $obtenido" >&2
  fi
}
yml="$(tr -d '\r' < "$CI_YML")"
cuenta() { grep -cF -- "$1" <<< "$yml" || true; }
contrato "los dos pasos que ejecutan el guion tienen id: exigir (agregador general y agregador de E2E)" 2 "$(grep -cE '^        id: exigir$' <<< "$yml" || true)"
contrato "el guion se ejecuta en esos dos pasos y en ninguno más" 2 "$(cuenta 'run: bash scripts/ci-exigir-dependencias.sh')"
contrato "seis pasos se saltan solo con integracion == saltada" 6 "$(cuenta "if: steps.exigir.outputs.integracion != 'saltada'")"
contrato "ningún paso exige == 'ejecutada' (fallaría abierto si faltara la salida)" 0 "$(cuenta "steps.exigir.outputs.integracion == 'ejecutada'")"
for paso in "Recoger el reparto de los bloques" "Comprobar que los cuatro bloques descubrieron lo mismo" "Comprobar que el reparto cubrio todas las clases" "Recoger la cobertura de los bloques de integración" "Comprobar que se ejecutaron todos los tests" "Umbral de cobertura del núcleo (ratchet)"; do
  contrato "«$paso» lleva la condición justo debajo" 1 "$(grep -FA1 -- "      - name: $paso" <<< "$yml" | grep -cF "if: steps.exigir.outputs.integracion != 'saltada'" || true)"
done
# El trinquete de la Web se salta solo si «Exigir…» o la descarga de su artefacto no pasaron (y entonces el job ya está
# en rojo). Si el id de la descarga desapareciera, la expresión se evaluaría vacía y el paso se saltaría en silencio.
contrato "la descarga de la cobertura de la Web lleva id: recoger-cobertura-web justo debajo" 1 "$(grep -FA1 -- "      - name: Recoger la cobertura de la Web (bUnit)" <<< "$yml" | grep -cxF "        id: recoger-cobertura-web" || true)"
contrato "el trinquete de la Web exige «Exigir…» y la descarga de su artefacto" 1 "$(grep -FA1 -- "      - name: Umbral de cobertura de la Web (ratchet)" <<< "$yml" | grep -cxF "        if: always() && steps.exigir.outcome == 'success' && steps.recoger-cobertura-web.outcome == 'success'" || true)"
contrato "el agregador corre siempre y depende de alcance, integración, E2E y el proxy de borde" 1 "$(sed -n '/^    needs: \[alcance, compilacion-y-unitarios, formato, tests-integracion, e2e-tests, extension-arneses, borde-caddy\]$/,/^    steps:$/p' <<< "$yml" | grep -cE '^    if: always\(\)$' || true)"
# El job del proxy de borde corre en todo evento: sin needs ni if (no lo salta `alcance`) ni continue-on-error, y
# ejecuta la medición. Si se saltara, el agregador lo vería como «skipped» y daría rojo, pero aquí se fija la causa.
cabecera_borde="$(sed -n '/^  borde-caddy:$/,/^  [a-z]/p' <<< "$yml")"
contrato "el job del proxy de borde existe y se llama como su check" 1 "$(grep -cxF '    name: Proxy de borde (Caddy de producción)' <<< "$cabecera_borde" || true)"
contrato "el job del proxy de borde no depende de nadie, no se salta ni se tolera en rojo" 0 "$(grep -cE '^    (needs|if|continue-on-error):|^        continue-on-error:' <<< "$cabecera_borde" || true)"
contrato "el job del proxy de borde ejecuta la medición" 1 "$(grep -cxF '        run: bash deploy/caddy-borde.tests.sh' <<< "$cabecera_borde" || true)"
# La guarda de orden de migraciones no tiene otra red: su arnés corre en el mismo job, y si alguien borra los pasos no
# queda nada que falle. Van en este job porque es el que corre siempre, también cuando `alcance` salta los tests.
pasos_previos="$(sed -n '/^  build-and-test:$/,/^        id: exigir$/p' <<< "$yml")"
contrato "el agregador prueba la guarda de orden de migraciones antes de «Exigir…»" 1 "$(grep -cF 'run: python3 scripts/verificar-orden-migraciones.tests.py' <<< "$pasos_previos" || true)"
contrato "el agregador ejecuta la guarda de orden de migraciones contra HEAD antes de «Exigir…»" 1 "$(grep -cF 'python3 scripts/verificar-orden-migraciones.py "$base" HEAD' <<< "$pasos_previos" || true)"
contrato "la guarda de orden de migraciones corre en la PR y en la cola" 1 "$(grep -FA1 -- "      - name: Comprobar el orden de las migraciones" <<< "$pasos_previos" | grep -cxF "        if: github.event_name == 'pull_request' || github.event_name == 'merge_group'" || true)"
contrato "el agregador prueba la guarda del modelo de migración" 1 "$(grep -cF 'run: python3 scripts/verificar-modelo-migracion.tests.py' <<< "$pasos_previos" || true)"
contrato "la guarda del modelo compara los mismos árboles en la PR y en la cola" 1 "$(grep -cF 'python3 scripts/verificar-modelo-migracion.py "$base" HEAD' <<< "$pasos_previos" || true)"
contrato "en la cola la guarda compara con lo que va delante (base_sha)" 1 "$(grep -cF 'BASE_COLA: ${{ github.event.merge_group.base_sha }}' <<< "$pasos_previos" || true)"
# Copia temprana de las dos guardas en «Detectar migraciones EF olvidadas», antes de instalar .NET: si se borra o se
# compara con otra base, el choque de migraciones vuelve a salir al final de la ruta larga y nada más avisa.
# El job entero hasta el siguiente: en YAML un `if:` o un `needs:` también vale debajo de `steps:`.
cabecera_temprana="$(sed -n '/^  migraciones-pendientes:$/,/^  [a-z]/p' <<< "$yml")"
pasos_tempranos="$(sed -n '/^  migraciones-pendientes:$/,/^      - name: Instalar .NET SDK$/p' <<< "$yml")"
contrato "el job temprano de migraciones no depende de nadie, no se salta ni se tolera en rojo (corre en todos los eventos)" 0 "$(grep -cE '^    (needs|if|continue-on-error):' <<< "$cabecera_temprana" || true)"
contrato "el job temprano de migraciones llega hasta el siguiente job (rango no vacío)" 1 "$(grep -cxF '    name: Detectar migraciones EF olvidadas' <<< "$cabecera_temprana" || true)"
contrato "ningún paso del job temprano se tolera en rojo" 0 "$(grep -cE '^        continue-on-error:' <<< "$cabecera_temprana" || true)"
contrato "el job temprano ejecuta la guarda de orden contra HEAD antes de instalar .NET" 1 "$(grep -cF 'python3 scripts/verificar-orden-migraciones.py "$base" HEAD' <<< "$pasos_tempranos" || true)"
contrato "el job temprano ejecuta la guarda del modelo contra HEAD antes de instalar .NET" 1 "$(grep -cF 'python3 scripts/verificar-modelo-migracion.py "$base" HEAD' <<< "$pasos_tempranos" || true)"
contrato "la guarda temprana corre en la PR y en la cola" 1 "$(grep -FA1 -- "      - name: Comprobar el orden de las migraciones (temprano)" <<< "$pasos_tempranos" | grep -cxF "        if: github.event_name == 'pull_request' || github.event_name == 'merge_group'" || true)"
contrato "en la cola la guarda temprana compara con lo que va delante (base_sha)" 1 "$(grep -cF 'BASE_COLA: ${{ github.event.merge_group.base_sha }}' <<< "$pasos_tempranos" || true)"
for par in "R_COMPILACION: \${{ needs.compilacion-y-unitarios.result }}" "R_FORMATO: \${{ needs.formato.result }}" "R_EXTENSION: \${{ needs.extension-arneses.result }}" "R_BORDE: \${{ needs.borde-caddy.result }}" "R_INTEGRACION: \${{ needs.tests-integracion.result }}" "R_E2E: \${{ needs.e2e-tests.result }}" "R_ALCANCE: \${{ needs.alcance.result }}" "ALCANCE_INTEGRACION: \${{ needs.alcance.outputs.integracion }}" "ALCANCE_E2E: \${{ needs.alcance.outputs.e2e }}" "EVENTO: \${{ github.event_name }}"; do
  contrato "el paso recibe $par" 1 "$([[ "$(cuenta "          $par")" -ge 1 ]] && echo 1 || echo 0)"
done
for salida in integracion e2e carga; do
  contrato "un job pesado solo se salta con $salida == 'false', nunca en merge_group, y solo corre sobre una compilación en verde" 1 "$(cuenta "    if: \${{ !cancelled() && needs.compilacion-compartida.result == 'success' && (github.event_name == 'merge_group' || needs.alcance.outputs.$salida != 'false') }}")"
done
contrato "los tres jobs pesados dependen de alcance y de la compilación compartida" 3 "$(grep -cE '^    needs: \[alcance, compilacion-compartida\]$' <<< "$yml" || true)"
contrato "los tres jobs pesados descargan el artefacto por la salida de la compilación, no por su propio run_attempt, en sus dos intentos" 6 "$(cuenta '          name: ${{ needs.compilacion-compartida.outputs.artefacto }}')"

# Agregador de los bloques de E2E. No es obligatorio en main: lo exige «Build, format y tests».
e2e_agregador="$(sed -n '/^  e2e-tests:$/,/^    steps:$/p' <<< "$yml")"
contrato "un único job se llama «Tests E2E (Playwright)»" 1 "$(grep -cE '^    name: Tests E2E \(Playwright\)$' <<< "$yml" || true)"
contrato "ese nombre es el del job e2e-tests" 1 "$(grep -cE '^    name: Tests E2E \(Playwright\)$' <<< "$e2e_agregador" || true)"
contrato "el agregador de E2E corre siempre" 1 "$(grep -cE '^    if: always\(\)$' <<< "$e2e_agregador" || true)"
contrato "el agregador de E2E depende de alcance y de los bloques" 1 "$(grep -cF -- '    needs: [alcance, e2e-bloques]' <<< "$e2e_agregador" || true)"
contrato "los bloques de E2E son el job e2e-bloques, con matriz de cuatro" 1 "$(sed -n '/^  e2e-bloques:$/,/^    steps:$/p' <<< "$yml" | grep -cF -- '        bloque: [1, 2, 3, 4]' || true)"
e2e_pasos="$(sed -n '/^  e2e-tests:$/,/^  load-test:$/p' <<< "$yml")"
contrato "el agregador de E2E usa el modo SOLO_E2E" 1 "$(grep -cF -- '          SOLO_E2E: "1"' <<< "$e2e_pasos" || true)"
contrato "el agregador de E2E recibe el resultado de los bloques" 1 "$(grep -cF -- '          R_E2E: ${{ needs.e2e-bloques.result }}' <<< "$e2e_pasos" || true)"
contrato "el agregador de E2E recibe el resultado y la salida de alcance" 2 "$(grep -cE '^          (R_ALCANCE: \$\{\{ needs\.alcance\.result \}\}|ALCANCE_E2E: \$\{\{ needs\.alcance\.outputs\.e2e \}\})$' <<< "$e2e_pasos" || true)"
contrato "cuatro pasos del agregador de E2E se saltan solo con e2e == saltada" 4 "$(grep -cF -- "        if: steps.exigir.outputs.e2e != 'saltada'" <<< "$e2e_pasos" || true)"
contrato "ningún paso exige e2e == 'ejecutada'" 0 "$(cuenta "steps.exigir.outputs.e2e == 'ejecutada'")"
# Con este artefacto, ci-alcance.sh se salta integración y E2E en main. Si se publicara sin haberlas ejecutado, o para
# otro árbol, llegaría a staging un commit que nadie ha probado, con todo en verde.
arbol="$(sed -n '/^      - name: Anotar el árbol probado$/,/^  migraciones-pendientes:$/p' <<< "$yml")"
contrato "el árbol se anota y se publica en los dos últimos pasos del agregador" 2 "$(grep -cE '^      - ' <<< "$arbol" || true)"
contrato "el árbol solo se anota en una PR para la que alcance pidió integración y E2E" 1 "$(grep -cxF "        if: github.event_name == 'pull_request' && needs.alcance.outputs.integracion == 'true' && needs.alcance.outputs.e2e == 'true'" <<< "$arbol" || true)"
contrato "el árbol anotado es el del commit que probó el run" 1 "$(grep -cxF '          test "$(git rev-parse HEAD)" = "$GITHUB_SHA"' <<< "$arbol" || true)"
contrato "el árbol anotado se lee de HEAD" 1 "$(grep -cxF "          arbol=\"\$(git rev-parse 'HEAD^{tree}')\"" <<< "$arbol" || true)"
contrato "el árbol solo se publica si se anotó" 1 "$(grep -cxF "        if: steps.arbol-probado.outcome == 'success'" <<< "$arbol" || true)"
contrato "el artefacto lleva el árbol anotado en el nombre" 1 "$(grep -cxF '          name: arbol-probado-${{ steps.arbol-probado.outputs.arbol }}' <<< "$arbol" || true)"
contrato "ni anotar ni publicar corren tras un paso en rojo ni se toleran en rojo" 0 "$(grep -cE 'always\(|failure\(|cancelled\(|continue-on-error' <<< "$arbol" || true)"
contrato "el agregador general sigue recibiendo el resultado del job e2e-tests" 1 "$(cuenta '          R_E2E: ${{ needs.e2e-tests.result }}')"
e2e_bloques="$(sed -n '/^  e2e-bloques:$/,/^  e2e-tests:$/p' <<< "$yml")"
# Único continue-on-error admitido: el del primer intento de descargar la compilación compartida, para que corra el
# segundo. El segundo no lo lleva, así que un fallo de los dos deja el bloque en rojo (DescargaAcotadaEnCiTests fija los
# dos pasos enteros). En cualquier otro sitio taparía un bloque en rojo.
primer_intento="$(grep -xFA4 -- "      - name: Descargar compilación compartida" <<< "$e2e_bloques" || true)"
segundo_intento="$(grep -xFA6 -- "      - name: Descargar compilación compartida (segundo intento)" <<< "$e2e_bloques" || true)"
contrato "el agregador de E2E no lleva continue-on-error (taparía un bloque en rojo)" 0 "$(grep -c 'continue-on-error' <<< "$e2e_pasos" || true)"
contrato "los bloques de E2E llevan un solo continue-on-error" 1 "$(grep -c 'continue-on-error' <<< "$e2e_bloques" || true)"
contrato "ese continue-on-error es el del primer intento de descarga" 1 "$(grep -cxF '        continue-on-error: true' <<< "$primer_intento" || true)"
contrato "al primer intento de descarga le sigue un segundo que corre si no salió bien" 1 "$(grep -cxF "        if: steps.descargar-compilacion.outcome != 'success'" <<< "$segundo_intento" || true)"
contrato "los bloques de E2E no se cancelan entre sí" 1 "$(grep -cF -- '      fail-fast: false' <<< "$e2e_bloques" || true)"
contrato "el reparto de cada bloque se pide sobre cuatro bloques, los de la matriz" 1 "$(grep -cF -- 'bash scripts/repartir-e2e-por-coleccion.sh 4 ${{ matrix.bloque }}' <<< "$e2e_bloques" || true)"
contrato "el agregador de E2E espera cuatro listados y cuatro repartos" 2 "$(grep -cE 'for b in 1 2 3 4; do' <<< "$e2e_pasos" || true)"
contrato "los bloques y el agregador de E2E fijan su propio suelo de clases (el global es el de integración)" 2 "$(grep -cF -- '          MINIMO_CLASES: "70"' <<< "$e2e_bloques$e2e_pasos" || true)"
contrato "el agregador de E2E no da por bueno un listado vacío" 1 "$(grep -cF -- 'if [ "$esperados" -le 0 ]; then' <<< "$e2e_pasos" || true)"
contrato "el agregador de E2E pone rojo si se ejecutan menos tests de los descubiertos" 1 "$(grep -cF -- 'if [ "$sumados" -lt "$esperados" ]; then' <<< "$e2e_pasos" || true)"

echo
echo "Pruebas: $PRUEBAS · Fallos: $FALLOS"
(( FALLOS == 0 )) || exit 1
