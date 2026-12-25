#!/bin/bash
# Prueba de la recepción y verificación de la imagen firmada en CI
# (recibir_imagen_firmada, verificar_firma_imagen, cargar_imagen_verificada),
# ejecutadas TAL CUAL desde ci-deploy.sh con `source` — mismo criterio que
# ci-deploy-secretos.tests.sh. `cosign` y `docker` son falsos: aquí se prueba
# qué exige el guion y en qué orden, no la criptografía de Sigstore (esa la
# ejercita de verdad el paso "Verificar la firma con la misma función que el
# VPS" del job `imagen` de deploy.yml, con la firma real del run).
set -euo pipefail

DIR_GUION="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$DIR_GUION/ci-deploy.sh"
FICHERO_FUENTE="$DIR_GUION/ci-deploy.sh"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

SHA_OK="0123456789abcdef0123456789abcdef01234567"
SHA_OTRO="89abcdef0123456789abcdef0123456789abcdef"

fallo() { echo "FALLO: $*" >&2; exit 1; }

# Tarball de prueba con saltos de línea y bytes nulos dentro: si la lectura de
# las dos líneas de cabecera consumiera de más, el tarball llegaría recortado.
printf 'linea1\nlinea2\n\000\001\377fin' > "$TMP/tarball"
# Bundle como el de cosign: el certificado va en base64 y el DER lleva el commit
# del workflow como texto, seguido del byte 0x30 ('0') de la extensión siguiente.
# Los hechos del certificado que cosign compararía van en claves aparte, que lee
# el cosign falso del caso 3.
escribir_bundle() {
    local destino="$1" commit="$2" disparador="${3:-workflow_run}" identidad="${4:-$IDENTIDAD_FIRMA_IMAGEN}" ref="${5:-refs/heads/main}" repositorio="${6:-$REPOSITORIO_FIRMA_IMAGEN}" der
    der="$(printf '\060\202\004(%s0\202\004(%s0' "$commit" "$commit" | base64 -w0)"
    printf '{"mediaType":"x", "verificationMaterial":{"certificate": {"rawBytes":"%s"}},\n"prueba":"sha=%s trigger=%s identity=%s ref=%s repository=%s"}' \
        "$der" "$commit" "$disparador" "$identidad" "$ref" "$repositorio" > "$destino"
}
escribir_bundle "$TMP/bundle" "$SHA_OK"
printf 'revision=%s\nsha256=%s\n' "$SHA_OK" "$(sha256sum "$TMP/tarball" | cut -d' ' -f1)" > "$TMP/manifiesto"

flujo() {
    base64 -w0 "$TMP/bundle"; echo
    base64 -w0 "$TMP/manifiesto"; echo
    cat "$TMP/tarball"
}

nuevo_dir() { local d; d="$(mktemp -d "$TMP/recibido.XXXXXX")"; echo "$d"; }

echo "=== Caso 1: un flujo válido por tubería llega entero y separado ==="
D1="$(nuevo_dir)"
flujo | recibir_imagen_firmada "$D1" > /dev/null
cmp -s "$D1/imagen.sigstore.json" "$TMP/bundle" || fallo "el bundle no llegó idéntico"
cmp -s "$D1/imagen.manifiesto" "$TMP/manifiesto" || fallo "el manifiesto no llegó idéntico"
cmp -s "$D1/imagen.tar.gz" "$TMP/tarball" || fallo "el tarball no llegó idéntico (¿se comió bytes la lectura de cabecera?)"
echo "OK: bundle, manifiesto y tarball llegan idénticos"

echo "=== Caso 2: rechazos de forma en la recepción ==="
espera_rechazo_recepcion() {
    local descripcion="$1" patron="$2" salida d
    d="$(nuevo_dir)"
    if salida="$(cat | recibir_imagen_firmada "$d" 2>&1)"; then
        fallo "$descripcion: se aceptó"
    fi
    printf '%s' "$salida" | grep -q "$patron" || fallo "$descripcion: mensaje inesperado: $salida"
    echo "OK: $descripcion"
}
printf '' | espera_rechazo_recepcion "stdin vacío (cliente anterior a este cambio)" "no llegó el bundle"
printf 'no es base64!\n' | espera_rechazo_recepcion "bundle que no es base64" "no es base64"
{ head -c "$MAX_CARACTERES_LINEA_BASE64" /dev/zero | tr '\0' 'A'; echo; } | espera_rechazo_recepcion "bundle demasiado largo" "supera"
{ base64 -w0 "$TMP/bundle"; echo; } | espera_rechazo_recepcion "sin manifiesto" "no llegó el manifiesto"
{ base64 -w0 "$TMP/bundle"; echo; base64 -w0 "$TMP/manifiesto"; echo; } | espera_rechazo_recepcion "sin tarball" "no llegó la imagen"
( MAX_BYTES_IMAGEN=4; flujo | espera_rechazo_recepcion "tarball por encima del límite" "supera" )

echo "=== Caso 3: verificación con un cosign falso que registra sus argumentos ==="
COSIGN_FALSO="$TMP/cosign"
cat > "$COSIGN_FALSO" <<'EOF'
#!/bin/bash
# Compara cada exigencia con los hechos del certificado, como el de verdad.
printf '%s\n' "$@" > "$COSIGN_ARGS"
declare -A pedido=()
while [ $# -gt 1 ]; do
    case "$1" in
        --bundle) bundle="$2"; shift ;;
        --certificate-identity) pedido[identity]="$2"; shift ;;
        --certificate-github-workflow-*) pedido["${1#--certificate-github-workflow-}"]="$2"; shift ;;
    esac
    shift
done
hechos=" $(sed -nE 's/.*"prueba":"([^"]*)".*/\1/p' "$bundle") "
for clave in "${!pedido[@]}"; do
    case "$hechos" in *" $clave=${pedido[$clave]} "*) ;; *) echo "falso: $clave no es ${pedido[$clave]}" >&2; exit 1 ;; esac
done
exit "${COSIGN_SALIDA:-0}"
EOF
chmod +x "$COSIGN_FALSO"
export COSIGN_ARGS="$TMP/cosign.args"

# Con el mismo commit en el certificado no hace falta git: el repositorio de
# estos casos no existe, y tocarlo fallaría.
REPO_FIRMA="$TMP/sin-repositorio"
COSIGN="$COSIGN_FALSO" verificar_firma_imagen "$D1" "$SHA_OK" "$REPO_FIRMA" > /dev/null || fallo "rechazó un envío válido"
ARGS="$(tr '\n' ' ' < "$COSIGN_ARGS")"
for esperado in \
    "verify-blob" \
    "--bundle $D1/imagen.sigstore.json" \
    "--certificate-identity https://github.com/christophercastrop/Project-Hydra/.github/workflows/deploy.yml@refs/heads/main" \
    "--certificate-oidc-issuer https://token.actions.githubusercontent.com" \
    "--certificate-github-workflow-repository christophercastrop/Project-Hydra" \
    "--certificate-github-workflow-ref refs/heads/main" \
    "--certificate-github-workflow-sha $SHA_OK" \
    "$D1/imagen.manifiesto"; do
    case " $ARGS " in
        *" $esperado "*) ;;
        *) fallo "cosign no recibió '$esperado' (recibió: $ARGS)" ;;
    esac
done
case "$ARGS" in
    *"--certificate-identity-regexp"*|*"--insecure"*) fallo "cosign recibió una opción que relaja la identidad: $ARGS" ;;
esac
echo "OK: identidad, emisor, repositorio y SHA exigidos a cosign, sobre el manifiesto"

echo "=== Caso 4: rechazos de la verificación (todos fallan cerrado) ==="
espera_rechazo_verificacion() {
    local descripcion="$1" dir="$2" sha="$3" patron="$4" salida
    if salida="$(verificar_firma_imagen "$dir" "$sha" "$REPO_FIRMA" 2>&1)"; then
        fallo "$descripcion: se aceptó"
    fi
    printf '%s' "$salida" | grep -q "$patron" || fallo "$descripcion: mensaje inesperado: $salida"
    echo "OK: $descripcion"
}
COSIGN="$TMP/no-existe" espera_rechazo_verificacion "sin cosign instalado" "$D1" "$SHA_OK" "cosign no está instalado"
COSIGN="$COSIGN_FALSO" COSIGN_SALIDA=1 espera_rechazo_verificacion "firma inválida" "$D1" "$SHA_OK" "firma de la imagen NO es válida"
COSIGN="$COSIGN_FALSO" espera_rechazo_verificacion "SHA con forma inválida" "$D1" "main" "SHA no válido"

D2="$(nuevo_dir)"; cp "$D1"/* "$D2"/
printf 'revision=%s\nsha256=%s\n' "$SHA_OTRO" "$(sha256sum "$TMP/tarball" | cut -d' ' -f1)" > "$D2/imagen.manifiesto"
COSIGN="$COSIGN_FALSO" espera_rechazo_verificacion "manifiesto firmado de otro commit" "$D2" "$SHA_OK" "es de $SHA_OTRO"

D3="$(nuevo_dir)"; cp "$D1"/* "$D3"/
printf 'otro contenido' > "$D3/imagen.tar.gz"
COSIGN="$COSIGN_FALSO" espera_rechazo_verificacion "tarball distinto del firmado" "$D3" "$SHA_OK" "no coincide con el hash firmado"

D4="$(nuevo_dir)"; cp "$D1"/* "$D4"/
printf 'revision=%s\nsha256=%s\nextra=1\n' "$SHA_OK" "$(sha256sum "$TMP/tarball" | cut -d' ' -f1)" > "$D4/imagen.manifiesto"
COSIGN="$COSIGN_FALSO" espera_rechazo_verificacion "manifiesto con una línea de más" "$D4" "$SHA_OK" "no tiene la forma esperada"

D5="$(nuevo_dir)"; cp "$D1"/* "$D5"/
printf 'x\nrevision=%s\nsha256=%s\n' "$SHA_OK" "$(sha256sum "$TMP/tarball" | cut -d' ' -f1)" > "$D5/imagen.manifiesto"
COSIGN="$COSIGN_FALSO" espera_rechazo_verificacion "manifiesto con una línea previa" "$D5" "$SHA_OK" "no tiene la forma esperada"

echo "=== Caso 4a: el workflow firmó sobre otro commit de main ==="
# Con `workflow_run`, el certificado lleva la punta de main al arrancar el run, no
# el commit que se despliega (run 51681749912). Repositorio e historia reales.
REMOTO_F="$TMP/firma.git"; REPO_FIRMA="$TMP/firma"
git init -q --bare "$REMOTO_F"; git init -q "$REPO_FIRMA"
git_f() { git -C "$REPO_FIRMA" -c user.name=prueba -c user.email=prueba@example.invalid "$@"; }
commit_f() { git_f commit -q --allow-empty -m "$1"; git_f rev-parse HEAD; }
git_f checkout -q -b main; git_f remote add origin "$REMOTO_F"
F1="$(commit_f uno)"; F2="$(commit_f dos)"; F3="$(commit_f tres)"
git_f push -q origin main
git_f checkout -q -b rama "$F2"; F_RAMA="$(commit_f rama)"; git_f checkout -q main
# envio <commit del manifiesto> <commit del certificado> [disparador identidad ref repositorio]
envio() {
    local d revision="$1"; shift
    d="$(nuevo_dir)"; cp "$TMP/tarball" "$d/imagen.tar.gz"
    printf 'revision=%s\nsha256=%s\n' "$revision" "$(sha256sum "$TMP/tarball" | cut -d' ' -f1)" > "$d/imagen.manifiesto"
    escribir_bundle "$d/imagen.sigstore.json" "$@"
    echo "$d"
}
export COSIGN="$COSIGN_FALSO"
verificar_firma_imagen "$(envio "$F2" "$F3")" "$F2" "$REPO_FIRMA" > /dev/null || fallo "main avanzó mientras corría la CI y se rechazó la imagen legítima"
echo "OK: main avanzó y la imagen del commit que pasó su CI se acepta"
grep -qx -- "$F3" "$COSIGN_ARGS" || fallo "a cosign no se le exigió el commit del certificado"
grep -qx workflow_run "$COSIGN_ARGS" || fallo "a cosign no se le exigió el disparador workflow_run"
espera_rechazo_verificacion "imagen de otro commit, firmada por el workflow legítimo" "$(envio "$F1" "$F3")" "$F2" "es de $F1"
espera_rechazo_verificacion "imagen firmada para el commit del workflow, no para el pedido" "$(envio "$F3" "$F3")" "$F2" "es de $F3"
espera_rechazo_verificacion "firmada por un workflow anterior al commit" "$(envio "$F2" "$F1")" "$F2" "no contiene $F2"
espera_rechazo_verificacion "firmada desde un commit que no está en main" "$(envio "$F2" "$F_RAMA")" "$F2" "que no está en main"
espera_rechazo_verificacion "firmada desde un commit que no existe" "$(envio "$F2" "$SHA_OTRO")" "$F2" "que no está en main"
espera_rechazo_verificacion "vía manual sobre otro commit" "$(envio "$F2" "$F3" workflow_dispatch)" "$F2" "trigger no es workflow_run"
BASE_ID="https://github.com/christophercastrop/Project-Hydra/.github/workflows"
for c in "$F2" "$F3"; do
    espera_rechazo_verificacion "otro workflow del mismo repositorio" "$(envio "$F2" "$c" workflow_run "$BASE_ID/ci.yml@refs/heads/main")" "$F2" "identity no es"
    espera_rechazo_verificacion "el mismo workflow desde otra rama" "$(envio "$F2" "$c" workflow_run "$BASE_ID/deploy.yml@refs/heads/otra" refs/heads/otra)" "$F2" "no es"
    espera_rechazo_verificacion "ref distinta con la identidad correcta" "$(envio "$F2" "$c" workflow_run "$IDENTIDAD_FIRMA_IMAGEN" refs/heads/otra)" "$F2" "ref no es refs/heads/main"
    espera_rechazo_verificacion "otro repositorio" "$(envio "$F2" "$c" workflow_run "$IDENTIDAD_FIRMA_IMAGEN" refs/heads/main otra/copia)" "$F2" "repository no es"
done
verificar_firma_imagen "$(envio "$F2" "$F2" workflow_dispatch)" "$F2" "$REPO_FIRMA" > /dev/null || fallo "rechazó la vía manual sobre su propio commit"
echo "OK: la vía manual vale sobre el commit que despliega"

# El certificado que se lee no puede ser distinto del que valida cosign.
DV="$(envio "$F2" "$F3")"; sed -i "s/sha=$F3/sha=$F1/" "$DV/imagen.sigstore.json"
espera_rechazo_verificacion "commit leído distinto del que valida cosign" "$DV" "$F2" "sha no es $F3"
DC="$(envio "$F2" "$F3")"; printf '{"cert":"antiguo"}' > "$DC/imagen.sigstore.json"
espera_rechazo_verificacion "bundle sin certificado reconocible" "$DC" "$F2" "no declara un único commit"
printf '{"certificate":{"rawBytes":"%s"}}' "$(printf '(%s0(%s0' "$F2" "$F3" | base64 -w0)" > "$DC/imagen.sigstore.json"
espera_rechazo_verificacion "certificado con dos commits distintos" "$DC" "$F2" "no declara un único commit"
printf '{"certificate":{"rawBytes":"%s"}}' "$(printf 'sin commit' | base64 -w0)" > "$DC/imagen.sigstore.json"
espera_rechazo_verificacion "certificado sin commit" "$DC" "$F2" "no declara un único commit"
DS="$(envio "$F2" "$F2")"
if salida="$(verificar_firma_imagen "$DS" "$F2" 2>&1)"; then fallo "aceptó sin repositorio con el que comparar"; fi
printf '%s' "$salida" | grep -q "falta el repositorio" || fallo "mensaje inesperado sin repositorio: $salida"
echo "OK: sin repositorio no se verifica"

# Una etiqueta llamada `main` no sustituye a la rama.
git_f push -q origin "$F_RAMA:refs/tags/main"
espera_rechazo_verificacion "etiqueta main hacia un commit que no está en main" "$(envio "$F2" "$F_RAMA")" "$F2" "que no está en main"
verificar_firma_imagen "$(envio "$F2" "$F3")" "$F2" "$REPO_FIRMA" > /dev/null || fallo "una etiqueta main impide desplegar"
echo "OK: una etiqueta main no cambia el resultado"
# avanzar_remoto <remoto>: añade un commit a su main desde otro clon, para que el
# repositorio que se prueba solo lo conozca si su propio fetch trae la rama.
avanzar_remoto() {
    local d; d="$(mktemp -d "$TMP/otro.XXXXXX")"
    git init -q "$d"; git -C "$d" fetch -q "$1" refs/heads/main; git -C "$d" checkout -q --detach FETCH_HEAD
    git -C "$d" -c user.name=prueba -c user.email=prueba@example.invalid commit -q --allow-empty -m avance
    git -C "$d" push -q "$1" HEAD:refs/heads/main; git -C "$d" rev-parse HEAD
}
F4="$(avanzar_remoto "$REMOTO_F")"
verificar_firma_imagen "$(envio "$F2" "$F4")" "$F2" "$REPO_FIRMA" > /dev/null || fallo "con una etiqueta main no se trae la rama"
echo "OK: con una etiqueta main se sigue trayendo la rama"

# Los pasos REALES del job `imagen`, extraídos de deploy.yml y ejecutados tal
# cual; solo se sustituye la dirección de GitHub por el remoto de prueba.
FICHERO_WORKFLOW="$DIR_GUION/../.github/workflows/deploy.yml"
# awk lee la entrada entera (`fin`, no `exit`): si sale antes, `tr` puede recibir
# SIGPIPE y, con pipefail, tumbar el guion con 141 según la carga de la máquina.
paso_de_deploy() {
    tr -d '\r' < "$FICHERO_WORKFLOW" | awk -v n="      - name: $1" '
        fin{next} $0==n{en=1;next} en&&/^      - name: /{fin=1;next} en&&/^        run: \|$/{r=1;next} en&&r{sub(/^          /,"");print}'
}
git -C "$REMOTO_F" config uploadpack.allowFilter true
P_MAIN="$(paso_de_deploy "Comprobar que el commit está en main")"
P_FIRMA="$(paso_de_deploy "Verificar la firma con la misma función que el VPS")"
[ -n "$P_MAIN" ] && [ -n "$P_FIRMA" ] || fallo "no se encontraron los pasos del job imagen en deploy.yml"
# job_imagen <commit que se despliega> <commit del certificado>
job_imagen() {
    local d; d="$(mktemp -d "$TMP/job.XXXXXX")"
    mkdir -p "$d/temp" "$d/ws/deploy"; cp "$COSIGN_FALSO" "$d/temp/cosign"; cp "$FICHERO_FUENTE" "$d/ws/deploy/"
    cp -r "$(envio "$1" "$2")" "$d/ws/imagen-despliegue"
    ( cd "$d/ws"; unset COSIGN
      export RUNNER_TEMP="$d/temp" GITHUB_REPOSITORY="$REPOSITORIO_FIRMA_IMAGEN" SHA_DESPLEGADO="$1"
      export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0="url.file://$REMOTO_F.insteadOf" GIT_CONFIG_VALUE_0="https://github.com/$REPOSITORIO_FIRMA_IMAGEN.git"
      bash -c "$P_MAIN" && bash -c "$P_FIRMA" ) 2>&1
}
salida="$(job_imagen "$F2" "$F3")" || fallo "los pasos del job imagen rechazan un commit legítimo con main avanzado: $salida"
salida="$(job_imagen "$F3" "$F3")" || fallo "los pasos del job imagen rechazan la punta de main: $salida"
if salida="$(job_imagen "$F_RAMA" "$F_RAMA")"; then fallo "el job imagen acepta un commit que no está en main"; fi
printf '%s' "$salida" | grep -q "no se construye" || fallo "el commit de fuera de main no se rechaza antes de traer su código: $salida"
if salida="$(job_imagen "$F2" "$F1")"; then fallo "el job imagen acepta la firma de un workflow anterior"; fi
printf '%s' "$salida" | grep -q "no contiene $F2" || fallo "mensaje inesperado: $salida"
L_EN_MAIN="$(grep -n 'name: Comprobar que el commit está en main' "$FICHERO_WORKFLOW" | cut -d: -f1)"
L_CODIGO="$(grep -n 'name: Obtener el código del SHA exacto' "$FICHERO_WORKFLOW" | head -1 | cut -d: -f1)"
[ "$L_EN_MAIN" -lt "$L_CODIGO" ] || fallo "deploy.yml trae el código antes de comprobar que está en main"
echo "OK: los pasos reales del job imagen aceptan main avanzado y rechazan lo que no está en main"
git_f remote set-url origin "$TMP/no-existe.git"
espera_rechazo_verificacion "sin poder leer main (falla cerrado)" "$(envio "$F2" "$F3")" "$F2" "git fetch de main falló"
unset COSIGN

# Certificado real, público en Rekor, de la firma del run 51681749912: comprueba
# que el commit se encuentra en un DER de Fulcio y no solo en los de prueba.
CERT_REAL="MIIHWTCCBt+gAwIBAgIUFFNg7lE8io9ksLLtlH07G9ZRoX8wCgYIKoZIzj0EAwMwNzEVMBMGA1UEChMMc2lnc3RvcmUuZGV2MR4wHAYDVQQDExVzaWdzdG9yZS1pbnRlcm1lZGlhdGUwHhcNMjYxMjI0MjMwMTE4WhcNMjYxMjI0MjMxMTE4WjAAMFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEAU0ldicq59tFyruzJ2Re8hDVdJQe4mdykIeB1edDS9lPmb8S+HmmIOrUZ/qSNYAJJvIzjHWYW6/DCf+218tUkaOCBf4wggX6MA4GA1UdDwEB/wQEAwIHgDATBgNVHSUEDDAKBggrBgEFBQcDAzAfBgNVHSMEGDAWgBTf0+nPViQRlvmo2OkoVaLGLhhkPzBuBgNVHREBAf8EZDBihmBodHRwczovL2dpdGh1Yi5jb20vY2hyaXN0b3BoZXJjYXN0cm9wL1Byb2plY3QtSHlkcmEvLmdpdGh1Yi93b3JrZmxvd3MvZGVwbG95LnltbEByZWZzL2hlYWRzL21haW4wOQYKKwYBBAGDvzABAQQraHR0cHM6Ly90b2tlbi5hY3Rpb25zLmdpdGh1YnVzZXJjb250ZW50LmNvbTAaBgorBgEEAYO/MAECBAx3b3JrZmxvd19ydW4wNgYKKwYBBAGDvzABAwQoN2FlODE3N2U3MDRiYzQ2MzNkOTMxNGJkMDdhMWUwNGY2N2JkNDljMTAXBgorBgEEAYO/MAEEBAlEZXNwbGVnYXIwLgYKKwYBBAGDvzABBQQgY2hyaXN0b3BoZXJjYXN0cm9wL1Byb2plY3QtSHlkcmEwHQYKKwYBBAGDvzABBgQPcmVmcy9oZWFkcy9tYWluMDsGCisGAQQBg78wAQgELQwraHR0cHM6Ly90b2tlbi5hY3Rpb25zLmdpdGh1YnVzZXJjb250ZW50LmNvbTBwBgorBgEEAYO/MAEJBGIMYGh0dHBzOi8vZ2l0aHViLmNvbS9jaHJpc3RvcGhlcmNhc3Ryb3AvUHJvamVjdC1IeWRyYS8uZ2l0aHViL3dvcmtmbG93cy9kZXBsb3kueW1sQHJlZnMvaGVhZHMvbWFpbjA4BgorBgEEAYO/MAEKBCoMKDdhZTgxNzdlNzA0YmM0NjMzZDkzMTRiZDA3YTFlMDRmNjdiZDQ5YzEwHQYKKwYBBAGDvzABCwQPDA1naXRodWItaG9zdGVkMEMGCisGAQQBg78wAQwENQwzaHR0cHM6Ly9naXRodWIuY29tL2NocmlzdG9waGVyY2FzdHJvcC9Qcm9qZWN0LUh5ZHJhMDgGCisGAQQBg78wAQ0EKgwoN2FlODE3N2U3MDRiYzQ2MzNkOTMxNGJkMDdhMWUwNGY2N2JkNDljMTAfBgorBgEEAYO/MAEOBBEMD3JlZnMvaGVhZHMvbWFpbjAaBgorBgEEAYO/MAEPBAwMCjE0NzgwOTY1MDMwNQYKKwYBBAGDvzABEAQnDCVodHRwczovL2dpdGh1Yi5jb20vY2hyaXN0b3BoZXJjYXN0cm9wMBkGCisGAQQBg78wAREECwwJMzA1NDQyMzA3MHAGCisGAQQBg78wARIEYgxgaHR0cHM6Ly9naXRodWIuY29tL2NocmlzdG9waGVyY2FzdHJvcC9Qcm9qZWN0LUh5ZHJhLy5naXRodWIvd29ya2Zsb3dzL2RlcGxveS55bWxAcmVmcy9oZWFkcy9tYWluMDgGCisGAQQBg78wARMEKgwoN2FlODE3N2U3MDRiYzQ2MzNkOTMxNGJkMDdhMWUwNGY2N2JkNDljMTAcBgorBgEEAYO/MAEUBA4MDHdvcmtmbG93X3J1bjBnBgorBgEEAYO/MAEVBFkMV2h0dHBzOi8vZ2l0aHViLmNvbS9jaHJpc3RvcGhlcmNhc3Ryb3AvUHJvamVjdC1IeWRyYS9hY3Rpb25zL3J1bnMvNTE2ODE3NDk5MTIvYXR0ZW1wdHMvMTAWBgorBgEEAYO/MAEWBAgMBnB1YmxpYzBeBgorBgEEAYO/MAEYBFAMTnJlcG86Y2hyaXN0b3BoZXJjYXN0cm9wQDMwNTQ0MjMwNy9Qcm9qZWN0LUh5ZHJhQDE0NzgwOTY1MDM6cmVmOnJlZnMvaGVhZHMvbWFpbjCBiQYKKwYBBAHWeQIEAgR7BHkAdwB1AN09MGrGxxEyYxkeHJlnNwKiSl643jyt/4eKcoAvKe6OAAABoqpJlSEAAAQDAEYwRAIgR3zXlwYWzehe0bInImff/G093CvDqxFafR6cizv83+ECIHaQieQkokOKySJJysj45iRz0JnwayiNHSaU74riLjvRMAoGCCqGSM49BAMDA2gAMGUCMCUqYO6j2c1mI+gZ22vXVwInaTt50T6FXMRt1vXbHfl3rIbxCmZCd3Jp7fQP/OTZvwIxAL5Oov/6dISQpEMRcuV/GBisRYQ1kcfrMnPAtdqObR79+CIvDUD8WsS0uBdPxZrjFw=="
printf '{"verificationMaterial":{"certificate":{"rawBytes":"%s"}}}' "$CERT_REAL" > "$TMP/bundle-real"
[ "$(commit_del_firmante "$TMP/bundle-real")" = "7ae8177e704bc4633d9314bd07a1e04f67bd49c1" ] || fallo "no se leyó el commit del certificado real"
echo "OK: lee el commit de un certificado real"

echo "=== Caso 4b: espacio en disco antes de recibir ==="
if ESPACIO_LIBRE_FORZADO=$(( MAX_BYTES_IMAGEN + RESERVA_BYTES_DISCO - 1 )) exigir_espacio_para_recibir "$TMP" 2>/dev/null; then
    fallo "aceptó recibir sin espacio para la imagen más la reserva"
fi
ESPACIO_LIBRE_FORZADO=$(( MAX_BYTES_IMAGEN + RESERVA_BYTES_DISCO )) exigir_espacio_para_recibir "$TMP" || fallo "rechazó con espacio suficiente"
echo "OK: exige MAX_BYTES_IMAGEN + reserva libres antes de recibir"

echo "=== Caso 4c: espacio para la imagen EXPANDIDA antes de docker load ==="
# gzip real: 100000 bytes de ceros se comprimen a unos cientos, así que solo
# pasa si el guion mide lo expandido y no lo comprimido.
EXPANDIDO=100000
DG="$(nuevo_dir)"
head -c "$EXPANDIDO" /dev/zero | gzip -c > "$DG/imagen.tar.gz"
[ "$(stat -c %s "$DG/imagen.tar.gz")" -lt $(( EXPANDIDO / 10 )) ] || fallo "el control no comprime: no distinguiría comprimido de expandido"
NECESARIO=$(( 2 * EXPANDIDO + RESERVA_BYTES_DISCO ))
docker() {
    case "$1" in
        info) [ "${DOCKER_SIN_RAIZ:-0}" = "1" ] && return 1; echo "$TMP" ;;
        *) return 0 ;;
    esac
}
espera_rechazo_carga() {
    local descripcion="$1" dir="$2" patron="$3" salida
    if salida="$(exigir_espacio_para_cargar "$dir" 2>&1)"; then
        fallo "$descripcion: se aceptó"
    fi
    printf '%s' "$salida" | grep -q "$patron" || fallo "$descripcion: mensaje inesperado: $salida"
    echo "OK: $descripcion"
}
ESPACIO_LIBRE_DOCKER_FORZADO=$(( NECESARIO - 1 )) espera_rechazo_carga "un byte menos que 2 × expandido + reserva" "$DG" "no hay espacio en $TMP para cargar"
ESPACIO_LIBRE_DOCKER_FORZADO="$NECESARIO" exigir_espacio_para_cargar "$DG" > /dev/null || fallo "rechazó con 2 × expandido + reserva libres"
echo "OK: acepta con exactamente 2 × expandido + reserva"
( MAX_BYTES_IMAGEN_EXPANDIDA=$(( EXPANDIDO - 1 )); ESPACIO_LIBRE_DOCKER_FORZADO=$(( 1 << 50 )) espera_rechazo_carga "expandida por encima de MAX_BYTES_IMAGEN_EXPANDIDA" "$DG" "expandida supera" )
# Tope muy por debajo de lo expandido: `head` cierra la tubería con gzip aún
# escribiendo (SIGPIPE). Debe salir «supera», no «gzip roto» ni un aborto.
( MAX_BYTES_IMAGEN_EXPANDIDA=1000; ESPACIO_LIBRE_DOCKER_FORZADO=$(( 1 << 50 )) espera_rechazo_carga "tope muy por debajo (gzip cortado por SIGPIPE)" "$DG" "expandida supera" )
( MAX_BYTES_IMAGEN_EXPANDIDA="$EXPANDIDO"; ESPACIO_LIBRE_DOCKER_FORZADO="$NECESARIO" exigir_espacio_para_cargar "$DG" > /dev/null ) || fallo "rechazó una imagen expandida justo en el límite"
echo "OK: acepta una imagen expandida justo en MAX_BYTES_IMAGEN_EXPANDIDA"
DR="$(nuevo_dir)"; printf 'esto no es gzip' > "$DR/imagen.tar.gz"
ESPACIO_LIBRE_DOCKER_FORZADO=$(( 1 << 50 )) espera_rechazo_carga "tarball que no es gzip" "$DR" "no es un gzip válido"
DOCKER_SIN_RAIZ=1 ESPACIO_LIBRE_DOCKER_FORZADO=$(( 1 << 50 )) espera_rechazo_carga "sin raíz de Docker medible (falla cerrado)" "$DG" "directorio raíz de Docker"
unset -f docker

echo "=== Caso 5: cargar_imagen_verificada comprueba etiqueta y revisión ==="
docker() {
    case "$1" in
        load) return "${DOCKER_LOAD_SALIDA:-0}" ;;
        image)
            [ "${DOCKER_SIN_IMAGEN:-0}" = "1" ] && return 1
            [ "$3" = "${IMAGEN_REPOSITORIO}:${SHA_OK}" ] || return 1
            echo "${REVISION_ETIQUETA:-$SHA_OK}" ;;
        *) return 0 ;;
    esac
}
cargar_imagen_verificada "$D1" "$SHA_OK" || fallo "rechazó una imagen con la revisión correcta"
if REVISION_ETIQUETA="$SHA_OTRO" cargar_imagen_verificada "$D1" "$SHA_OK" 2>/dev/null; then fallo "aceptó una revisión distinta"; fi
if DOCKER_SIN_IMAGEN=1 cargar_imagen_verificada "$D1" "$SHA_OK" 2>/dev/null; then fallo "aceptó un tarball sin la etiqueta esperada"; fi
if DOCKER_LOAD_SALIDA=1 cargar_imagen_verificada "$D1" "$SHA_OK" 2>/dev/null; then fallo "siguió tras un docker load fallido"; fi
unset -f docker
echo "OK: etiqueta caemanager:<sha> y revisión OCI exigidas"

echo "=== Caso 6: orden en main() — SHA, disco, recibir, verificar, y solo entonces checkout, cargar y up sin build ==="
# Anclas de línea completa: un comentario que mencione la misma orden no cuenta.
# `|| true`: sin él, un ancla ausente abortaba en silencio por set -e/pipefail
# en vez de llegar al `fallo` que nombra la línea que falta.
linea() { grep -n -x -- "$1" "$FICHERO_FUENTE" | head -1 | cut -d: -f1 || true; }
L_SHA="$(linea 'if ! \[\[ "\${SHA:-}" =~ ^\[0-9a-f\]{40}\$ \]\]; then')"
L_CERROJO="$(linea 'if ! flock -w 600 9; then')"
L_NO_RETROCEDER="$(linea 'exigir_no_retroceder /opt/talveg "\$ENTORNO" "\$SHA" || exit 1')"
L_LIBERAR="$(linea 'bash /opt/talveg/deploy/liberar-disco.sh < /dev/null')"
L_ESPACIO="$(linea 'exigir_espacio_para_recibir /var/tmp || exit 1')"
L_MKTEMP="$(linea 'DIR_IMAGEN="\$(mktemp -d /var/tmp/ci-deploy-imagen.XXXXXX)"')"
L_TRAP="$(linea "trap 'rm -rf \"\\\$DIR_IMAGEN\"' EXIT")"
L_RECIBIR="$(linea 'recibir_imagen_firmada "\$DIR_IMAGEN" || exit 1')"
L_VERIFICAR="$(linea 'verificar_firma_imagen "\$DIR_IMAGEN" "\$SHA" /opt/talveg || exit 1')"
L_ESPACIO_CARGA="$(linea 'exigir_espacio_para_cargar "\$DIR_IMAGEN" || exit 1')"
L_RESOLVER="$(linea 'bash /opt/talveg/deploy/resolve-deploy-sha.sh /opt/talveg "\$SHA" < /dev/null')"
L_CARGAR="$(linea '    if ! cargar_imagen_verificada "\$DIR_IMAGEN" "\$SHA"; then')"
L_EXPORT="$(linea '    export IMAGEN_TAG="\$SHA"')"
L_UP="$(linea '    if ! bash /opt/talveg/deploy/relevo-app.sh desplegar "\$ENTORNO" "\$SHA" < /dev/null; then')"
for v in L_CERROJO L_SHA L_NO_RETROCEDER L_LIBERAR L_ESPACIO L_MKTEMP L_TRAP L_RECIBIR L_VERIFICAR L_ESPACIO_CARGA L_RESOLVER L_CARGAR L_EXPORT L_UP; do
    [ -n "${!v}" ] || fallo "no se localizó $v (línea exacta) en ci-deploy.sh"
done
ordenadas=(L_CERROJO L_SHA L_NO_RETROCEDER L_LIBERAR L_ESPACIO L_MKTEMP L_TRAP L_RECIBIR L_VERIFICAR L_ESPACIO_CARGA L_RESOLVER L_CARGAR L_EXPORT L_UP)
for (( k=1; k<${#ordenadas[@]}; k++ )); do
    a="${ordenadas[k-1]}"; b="${ordenadas[k]}"
    [ "${!a}" -lt "${!b}" ] || fallo "$a (${!a}) no va antes que $b (${!b})"
done
[ "$L_TRAP" -eq $(( L_MKTEMP + 1 )) ] || fallo "el trap de limpieza no va justo tras el mktemp"
if grep -nE 'docker compose .*[[:space:]]build([[:space:]]|$)' "$FICHERO_FUENTE" | grep -v '^[0-9]*:[[:space:]]*#'; then
    fallo "ci-deploy.sh vuelve a compilar en el VPS"
fi
echo "OK: cerrojo < SHA < no retroceder < liberar disco < espacio < mktemp+trap < recibir < verificar < espacio expandido < checkout < cargar < export < up --no-build; sin build en el VPS"

echo "=== Caso 6a: exigir_no_retroceder, con un repositorio git y un historial reales ==="
REPO_PRUEBA="$TMP/repo"; REMOTO="$TMP/remoto.git"
git init -q --bare "$REMOTO"
git init -q "$REPO_PRUEBA"
git_prueba() { git -C "$REPO_PRUEBA" -c user.name=prueba -c user.email=prueba@example.invalid "$@"; }
git_prueba checkout -q -b main
git_prueba remote add origin "$REMOTO"
commit_prueba() { git_prueba commit -q --allow-empty -m "$1"; git_prueba rev-parse HEAD; }
C1="$(commit_prueba uno)"; C2="$(commit_prueba dos)"; C3="$(commit_prueba tres)"
git_prueba checkout -q -b rama "$C1"
C_RAMA="$(commit_prueba divergente)"
git_prueba checkout -q main
git_prueba push -q origin main
mkdir -p "$REPO_PRUEBA/deploy"; cp "$DIR_GUION/imagenes-retenidas.sh" "$REPO_PRUEBA/deploy/"
export DIR_HISTORIAL_DESPLIEGUES="$TMP/historial"; mkdir -p "$DIR_HISTORIAL_DESPLIEGUES"
en_marcha() { : > "$DIR_HISTORIAL_DESPLIEGUES/staging"; for s in "$@"; do echo "2026-12-24T00:00:00Z $s" >> "$DIR_HISTORIAL_DESPLIEGUES/staging"; done; }
espera_retroceso() {
    local descripcion="$1" sha="$2" patron="$3" salida
    if salida="$(exigir_no_retroceder "$REPO_PRUEBA" staging "$sha" 2>&1)"; then fallo "$descripcion: se aceptó"; fi
    printf '%s' "$salida" | grep -q "$patron" || fallo "$descripcion: mensaje inesperado: $salida"
    echo "OK: $descripcion"
}
en_marcha "$C1" "$C2"
exigir_no_retroceder "$REPO_PRUEBA" staging "$C3" || fallo "rechazó un commit posterior"
exigir_no_retroceder "$REPO_PRUEBA" staging "$C2" || fallo "rechazó volver a desplegar el mismo commit"
echo "OK: pasan el mismo commit y uno posterior"
grep -qxF 'MENSAJE_RUN_OBSOLETO="run obsoleto para despliegue"' "$DIR_GUION/../scripts/esperar-ci.sh" || fallo "esperar-ci.sh ya no busca ese mensaje: el descarte saldría como despliegue fallido"
espera_retroceso "el descarte lleva el mensaje que busca esperar-ci.sh" "$C1" "run obsoleto para despliegue"
espera_retroceso "un commit anterior al desplegado" "$C1" "no se despliega hacia atrás"
espera_retroceso "un commit que no desciende del desplegado" "$C_RAMA" "no se despliega hacia atrás"
espera_retroceso "un commit que no existe" "$SHA_OTRO" "no pudo comparar"
# Cuenta la última línea, no la más reciente de main.
en_marcha "$C3" "$C1"
exigir_no_retroceder "$REPO_PRUEBA" staging "$C2" || fallo "no comparó con el último desplegado"
echo "OK: compara con la última entrada del historial"
git_prueba push -q origin "$C_RAMA:refs/tags/main"
en_marcha "$C1"
exigir_no_retroceder "$REPO_PRUEBA" staging "$(avanzar_remoto "$REMOTO")" || fallo "una etiqueta main impide traer la rama"
echo "OK: una etiqueta main no impide ver el commit nuevo"
printf 'basura\n' > "$DIR_HISTORIAL_DESPLIEGUES/staging"
espera_retroceso "historial sin ninguna entrada válida" "$C3" "no se pudo leer el último despliegue"
en_marcha "$C1"
git_prueba remote set-url origin "$TMP/no-existe.git"
espera_retroceso "git fetch fallido" "$C3" "git fetch de main falló"
rm "$DIR_HISTORIAL_DESPLIEGUES/staging"
salida="$(exigir_no_retroceder "$REPO_PRUEBA" staging "$C1" 2>&1)" || fallo "bloqueó un entorno sin historial"
printf '%s' "$salida" | grep -q "no tiene historial" || fallo "no avisó de que falta el historial"
echo "OK: un entorno sin historial solo avisa"
unset DIR_HISTORIAL_DESPLIEGUES

echo "=== Caso 6b: el productor REAL de deploy.yml es compatible con recibir_imagen_firmada ==="
# Se extrae de deploy.yml el bloque `{ ... } | ssh` de cada job y se ejecuta
# tal cual, con `ssh` sustituido por recibir_imagen_firmada.
WORKFLOW="$DIR_GUION/../.github/workflows/deploy.yml"
mapfile -t BLOQUES < <(awk '/^          \{$/{b="";on=1;next} on&&/^          \} \| ssh /{print b;on=0;next} on{sub(/^            /,"");b=b $0 ";"}' "$WORKFLOW")
[ "${#BLOQUES[@]}" -eq 2 ] || fallo "se esperaban 2 productores (staging y producción) en deploy.yml; hay ${#BLOQUES[@]}"
mkdir -p "$TMP/runner/imagen-despliegue"
cp "$TMP/bundle" "$TMP/runner/imagen-despliegue/imagen.sigstore.json"
cp "$TMP/manifiesto" "$TMP/runner/imagen-despliegue/imagen.manifiesto"
cp "$TMP/tarball" "$TMP/runner/imagen-despliegue/imagen.tar.gz"
for bloque in "${BLOQUES[@]}"; do
    D6="$(nuevo_dir)"
    ( cd "$TMP/runner" && eval "{ $bloque }" ) | recibir_imagen_firmada "$D6" > /dev/null
    cmp -s "$D6/imagen.sigstore.json" "$TMP/bundle" && cmp -s "$D6/imagen.manifiesto" "$TMP/manifiesto" && cmp -s "$D6/imagen.tar.gz" "$TMP/tarball" \
        || fallo "el productor de deploy.yml no produce lo que recibir_imagen_firmada espera: $bloque"
done
echo "OK: los dos productores de deploy.yml llegan idénticos al VPS"

echo "=== Caso 7: los compose del VPS arrancan caemanager:\${IMAGEN_TAG} sin poder compilar ==="
for f in docker-compose.produccion.yml docker-compose.staging.yml; do
    n="$(grep -c '^    image: caemanager:\${IMAGEN_TAG:-sin-etiqueta}$' "$DIR_GUION/local/$f")"
    [ "$n" -eq 2 ] || fallo "$f tiene $n servicios con image: caemanager:\${IMAGEN_TAG:-sin-etiqueta} (se esperan 2: app y migrador)"
    n="$(grep -c '^    pull_policy: never$' "$DIR_GUION/local/$f")"
    [ "$n" -eq 2 ] || fallo "$f tiene $n pull_policy: never (se esperan 2)"
    if grep -n '^    build:' "$DIR_GUION/local/$f"; then
        fallo "$f vuelve a tener build: — un up manual compilaría en el VPS"
    fi
done
echo "OK: app y migrador de ambos stacks usan la imagen cargada y no pueden compilar"

echo "TODAS LAS PRUEBAS PASARON"
