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
printf '{"bundle":"de prueba"}' > "$TMP/bundle"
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
printf '%s\n' "$@" > "$COSIGN_ARGS"
exit "${COSIGN_SALIDA:-0}"
EOF
chmod +x "$COSIGN_FALSO"
export COSIGN_ARGS="$TMP/cosign.args"

COSIGN="$COSIGN_FALSO" verificar_firma_imagen "$D1" "$SHA_OK" > /dev/null || fallo "rechazó un envío válido"
ARGS="$(tr '\n' ' ' < "$COSIGN_ARGS")"
for esperado in \
    "verify-blob" \
    "--bundle $D1/imagen.sigstore.json" \
    "--certificate-identity https://github.com/HydraProyect/Project-Hydra/.github/workflows/deploy.yml@refs/heads/main" \
    "--certificate-oidc-issuer https://token.actions.githubusercontent.com" \
    "--certificate-github-workflow-repository HydraProyect/Project-Hydra" \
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
    if salida="$(verificar_firma_imagen "$dir" "$sha" 2>&1)"; then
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

echo "=== Caso 4a: clave propia temporal del plan B (caducidad y doble vía) ==="
# cosign falso que distingue las dos vías: acepta la OIDC solo si
# COSIGN_ACEPTA=oidc y la de clave solo si COSIGN_ACEPTA=clave y la clave es la
# instalada. Registra una línea por llamada, para saber qué vías se intentaron.
COSIGN_VIAS="$TMP/cosign-vias"
cat > "$COSIGN_VIAS" <<'EOF'
#!/bin/bash
printf '%s\n' "$*" >> "$COSIGN_LLAMADAS"
args=" $* "
case "$args" in
    *" --certificate-identity "*) [ "${COSIGN_ACEPTA:-}" = "oidc" ] && exit 0; exit 1 ;;
    *" --key $CLAVE_ESPERADA "*) [ "${COSIGN_ACEPTA:-}" = "clave" ] && exit 0; exit 1 ;;
    *) exit 1 ;;
esac
EOF
chmod +x "$COSIGN_VIAS"
export COSIGN_LLAMADAS="$TMP/cosign.llamadas"
CLAVE_INSTALADA="$TMP/cosign-firma-propia.pub"
printf 'clave publica de prueba\n' > "$CLAVE_INSTALADA"
export CLAVE_ESPERADA="$CLAVE_INSTALADA"

# La constante es exactamente 2026-12-31 23:59:59 en Europe/Madrid. Si la
# máquina no tiene tzdata (Git Bash en Windows trata TZ desconocida como UTC),
# se comprueba contra UTC+1, que es el desfase de Madrid en invierno.
madrid_verano="$(TZ=Europe/Madrid date -d '2026-07-01 12:00:00' +%s)"
utc_verano="$(TZ=UTC date -d '2026-07-01 12:00:00' +%s)"
if [ $(( utc_verano - madrid_verano )) -eq 7200 ]; then
    esperado="$(TZ=Europe/Madrid date -d '2026-12-31 23:59:59' +%s)"
else
    echo "AVISO: sin tzdata para Europe/Madrid; se comprueba contra 2026-12-31 22:59:59 UTC"
    esperado="$(TZ=UTC date -d '2026-12-31 22:59:59' +%s)"
fi
[ "$esperado" = "$CADUCIDAD_FIRMA_PROPIA_EPOCH" ] || fallo "CADUCIDAD_FIRMA_PROPIA_EPOCH=$CADUCIDAD_FIRMA_PROPIA_EPOCH no es 2026-12-31 23:59:59 Europe/Madrid ($esperado)"
[ "$CADUCIDAD_FIRMA_PROPIA_EPOCH" = "1798757999" ] || fallo "la caducidad de la clave propia cambió sin cambiar este test"
[ "$CLAVE_PUBLICA_FIRMA_PROPIA" = "/etc/talveg/cosign-firma-propia.pub" ] || fallo "la ruta de la clave pública cambió sin cambiar este test"
if grep -nE '^[^#]*(CLAVE_PUBLICA_FIRMA_PROPIA|CADUCIDAD_FIRMA_PROPIA_EPOCH)=["]?\$\{' "$FICHERO_FUENTE"; then
    fallo "la ruta o la caducidad de la clave propia se pueden tomar del entorno"
fi
# Prueba de comportamiento, no de texto: con las dos variables ya en el entorno,
# un `source` nuevo tiene que dejar los valores fijos.
valores="$(env CLAVE_PUBLICA_FIRMA_PROPIA=/tmp/clave-del-atacante.pub CADUCIDAD_FIRMA_PROPIA_EPOCH=9999999999 \
    bash -c 'source "$1"; printf "%s %s" "$CLAVE_PUBLICA_FIRMA_PROPIA" "$CADUCIDAD_FIRMA_PROPIA_EPOCH"' _ "$FICHERO_FUENTE")"
[ "$valores" = "/etc/talveg/cosign-firma-propia.pub 1798757999" ] || fallo "el entorno cambia la ruta o la caducidad de la clave propia: '$valores'"
echo "OK: caducidad 2026-12-31 23:59:59 hora peninsular y ruta fija, no tomadas del entorno"

# Ejecuta verificar_firma_imagen con la clave instalada y el reloj en $1.
verificar_con_reloj() {
    local reloj="$1"; shift
    (
        CLAVE_PUBLICA_FIRMA_PROPIA="$CLAVE_INSTALADA"
        ahora_epoch() { printf '%s\n' "$reloj"; }
        : > "$COSIGN_LLAMADAS"
        COSIGN="$COSIGN_VIAS" verificar_firma_imagen "$@"
    )
}
espera_rechazo_clave() {
    local descripcion="$1" reloj="$2" patron="$3" salida
    if salida="$(verificar_con_reloj "$reloj" "$D1" "$SHA_OK" 2>&1)"; then
        fallo "$descripcion: se aceptó"
    fi
    printf '%s' "$salida" | grep -q "$patron" || fallo "$descripcion: mensaje inesperado: $salida"
    echo "OK: $descripcion"
}
VIGENTE="$CADUCIDAD_FIRMA_PROPIA_EPOCH"
CADUCADA=$(( CADUCIDAD_FIRMA_PROPIA_EPOCH + 1 ))

# Válida: clave propia, en el último segundo vigente.
salida="$(COSIGN_ACEPTA=clave verificar_con_reloj "$VIGENTE" "$D1" "$SHA_OK" 2>&1)" || fallo "rechazó una firma de clave propia vigente: $salida"
printf '%s' "$salida" | grep -q "clave propia TEMPORAL" || fallo "aceptó sin avisar de la vía temporal: $salida"
grep -q -- "--certificate-identity $IDENTIDAD_FIRMA_IMAGEN" "$COSIGN_LLAMADAS" || fallo "no intentó primero la vía OIDC"
LLAMADA_CLAVE="$(grep -- '--key ' "$COSIGN_LLAMADAS" || true)"
[ "$LLAMADA_CLAVE" = "verify-blob --bundle $D1/imagen.sigstore.json --key $CLAVE_INSTALADA $D1/imagen.manifiesto" ] \
    || fallo "la llamada de clave propia no es la esperada: '$LLAMADA_CLAVE'"
case "$(cat "$COSIGN_LLAMADAS")" in
    *"--insecure"*|*"--certificate-identity-regexp"*|*"--offline"*|*"tlog"*) fallo "una llamada relaja la verificación: $(cat "$COSIGN_LLAMADAS")" ;;
esac
echo "OK: clave propia vigente aceptada, tras intentar OIDC, sin opciones que relajen"

# La vía OIDC sigue aceptándose, también con la clave propia caducada.
COSIGN_ACEPTA=oidc verificar_con_reloj "$CADUCADA" "$D1" "$SHA_OK" > /dev/null || fallo "rechazó una firma OIDC de GitHub con la clave propia caducada"
grep -q -- '--key ' "$COSIGN_LLAMADAS" && fallo "probó la clave propia aunque la OIDC ya valía"
echo "OK: la identidad OIDC de GitHub sigue valiendo, antes y después de la caducidad"

# Clave caducada: un segundo después, rechazo y sin llegar a llamar a cosign con --key.
COSIGN_ACEPTA=clave espera_rechazo_clave "clave propia caducada (un segundo después)" "$CADUCADA" "caducó"
grep -q -- '--key ' "$COSIGN_LLAMADAS" && fallo "con la clave caducada aún se llamó a cosign con --key"
COSIGN_ACEPTA=clave espera_rechazo_clave "reloj ilegible (falla cerrado)" "no-es-un-numero" "caducó"
COSIGN_ACEPTA=clave espera_rechazo_clave "reloj vacío (falla cerrado)" "" "caducó"

# Firma ajena: ni OIDC ni la clave instalada la validan.
COSIGN_ACEPTA=ninguna espera_rechazo_clave "firma ajena (ni OIDC ni clave propia)" "$VIGENTE" "ni la identidad OIDC"

# Sin clave pública instalada, la vía de clave no existe.
salida=""
if salida="$(CLAVE_PUBLICA_FIRMA_PROPIA="$TMP/no-instalada.pub"; ahora_epoch() { echo "$VIGENTE"; }; : > "$COSIGN_LLAMADAS"; COSIGN_ACEPTA=clave COSIGN="$COSIGN_VIAS" verificar_firma_imagen "$D1" "$SHA_OK" 2>&1)"; then
    fallo "sin clave instalada: se aceptó"
fi
printf '%s' "$salida" | grep -q "sin clave propia instalada" || fallo "sin clave instalada: mensaje inesperado: $salida"
echo "OK: sin clave pública instalada no hay vía de clave propia"

# Artefacto sin firma: bundle vacío o ausente, rechazo sin llamar a cosign.
DS="$(nuevo_dir)"; cp "$D1"/* "$DS"/
: > "$DS/imagen.sigstore.json"
for caso in vacío ausente; do
    [ "$caso" = ausente ] && rm -f "$DS/imagen.sigstore.json"
    if salida="$(COSIGN_ACEPTA=clave verificar_con_reloj "$VIGENTE" "$DS" "$SHA_OK" 2>&1)"; then
        fallo "artefacto con bundle $caso: se aceptó"
    fi
    printf '%s' "$salida" | grep -q "sin firma" || fallo "artefacto con bundle $caso: mensaje inesperado: $salida"
    [ -s "$COSIGN_LLAMADAS" ] && fallo "artefacto con bundle $caso: se llamó a cosign"
    echo "OK: artefacto sin firma (bundle $caso) rechazado sin llamar a cosign"
done

# Con la clave propia válida, el manifiesto y el hash se siguen exigiendo.
if COSIGN_ACEPTA=clave verificar_con_reloj "$VIGENTE" "$D2" "$SHA_OK" > /dev/null 2>&1; then
    fallo "clave propia: aceptó un manifiesto firmado de otro commit"
fi
if COSIGN_ACEPTA=clave verificar_con_reloj "$VIGENTE" "$D3" "$SHA_OK" > /dev/null 2>&1; then
    fallo "clave propia: aceptó un tarball distinto del firmado"
fi
echo "OK: con clave propia se siguen exigiendo el SHA del manifiesto y el hash del tarball"

echo "=== Caso 4d: la clave propia no puede degradar el ci-deploy.sh del VPS ==="
# Repositorio real: un remoto «origin» con dos commits en main. VIEJO trae un
# ci-deploy.sh sin la caducidad (como los anteriores a este cambio); NUEVO trae
# el de este árbol. Una rama fuera de main hace de commit no ancestro.
REMOTO="$TMP/origen.git"; CLON="$TMP/talveg"
git init -q --bare "$REMOTO"
git init -q "$TMP/autor"
(
    cd "$TMP/autor"
    git config user.email prueba@example.invalid; git config user.name prueba
    git checkout -q -b main
    mkdir -p deploy
    printf '#!/bin/bash\n# política antigua: compila sin verificar firma\n' > deploy/ci-deploy.sh
    git add deploy/ci-deploy.sh; git commit -q -m viejo
    # Con la caducidad pero sin esta guarda: el siguiente salto ya no se frenaría.
    grep -vxF 'exigir_politica_de_firma_en_destino /opt/talveg "$SHA" || exit 1' "$FICHERO_FUENTE" > deploy/ci-deploy.sh
    git commit -q --allow-empty -am sin-guarda   # vacío solo si un mutante ya quitó la guarda
    cp "$FICHERO_FUENTE" deploy/ci-deploy.sh
    git add deploy/ci-deploy.sh; git commit -q --allow-empty -m nuevo
    git push -q "$REMOTO" main
    git checkout -q -b fuera HEAD~1
    cp "$FICHERO_FUENTE" deploy/ci-deploy.sh; git commit -q --allow-empty -am fuera-de-main
)
SHA_VIEJO="$(git -C "$TMP/autor" rev-parse main~2)"
SHA_SIN_GUARDA="$(git -C "$TMP/autor" rev-parse main~1)"
SHA_NUEVO="$(git -C "$TMP/autor" rev-parse main)"
SHA_FUERA="$(git -C "$TMP/autor" rev-parse fuera)"
git clone -q "$REMOTO" "$CLON"
git -C "$CLON" fetch -q "$TMP/autor" fuera   # el objeto existe en local, pero no está en main

espera_rechazo_politica() {
    local descripcion="$1" via="$2" sha="$3" patron="$4" salida
    if salida="$(VIA_FIRMA_IMAGEN="$via"; exigir_politica_de_firma_en_destino "$CLON" "$sha" 2>&1)"; then
        fallo "$descripcion: se aceptó"
    fi
    printf '%s' "$salida" | grep -q "$patron" || fallo "$descripcion: mensaje inesperado: $salida"
    echo "OK: $descripcion"
}
( VIA_FIRMA_IMAGEN=clave; exigir_politica_de_firma_en_destino "$CLON" "$SHA_NUEVO" ) || fallo "clave propia: rechazó un destino con la misma política"
echo "OK: clave propia hacia un commit de main con la política de caducidad"
espera_rechazo_politica "clave propia hacia un ci-deploy.sh sin caducidad (degradación)" clave "$SHA_VIEJO" "degradaría"
espera_rechazo_politica "clave propia hacia un ci-deploy.sh con caducidad pero sin esta guarda" clave "$SHA_SIN_GUARDA" "degradaría"
espera_rechazo_politica "clave propia hacia un commit fuera de main" clave "$SHA_FUERA" "ancestro de origin/main"
espera_rechazo_politica "clave propia hacia un commit inexistente" clave "$SHA_OTRO" "ancestro de origin/main"
espera_rechazo_politica "vía de firma desconocida (vacía)" "" "$SHA_NUEVO" "no consta por qué vía"
espera_rechazo_politica "vía de firma desconocida (otra)" "sin-firma" "$SHA_NUEVO" "no consta por qué vía"
( VIA_FIRMA_IMAGEN=oidc; exigir_politica_de_firma_en_destino "$TMP/no-es-un-repo" "$SHA_VIEJO" ) || fallo "OIDC: la guarda de la clave propia bloqueó la vía OIDC"
echo "OK: la vía OIDC no pasa por esta guarda"
# verificar_firma_imagen deja la vía correcta, y la reinicia en cada llamada.
( VIA_FIRMA_IMAGEN=clave; COSIGN_ACEPTA=oidc verificar_con_reloj "$VIGENTE" "$D1" "$SHA_OK" > /dev/null; ) || fallo "OIDC válida rechazada"
via="$(CLAVE_PUBLICA_FIRMA_PROPIA="$CLAVE_INSTALADA"; ahora_epoch() { echo "$VIGENTE"; }; COSIGN_ACEPTA=clave COSIGN="$COSIGN_VIAS" verificar_firma_imagen "$D1" "$SHA_OK" > /dev/null; echo "$VIA_FIRMA_IMAGEN")"
[ "$via" = "clave" ] || fallo "tras una firma de clave, VIA_FIRMA_IMAGEN='$via'"
via="$(VIA_FIRMA_IMAGEN=clave; COSIGN="$COSIGN_FALSO" verificar_firma_imagen "$D1" "$SHA_OK" > /dev/null; echo "$VIA_FIRMA_IMAGEN")"
[ "$via" = "oidc" ] || fallo "tras una firma OIDC, VIA_FIRMA_IMAGEN='$via' (no se reinició)"
via="$(VIA_FIRMA_IMAGEN=clave; COSIGN="$COSIGN_FALSO" COSIGN_SALIDA=1 verificar_firma_imagen "$D1" "$SHA_OK" > /dev/null 2>&1; echo "$VIA_FIRMA_IMAGEN")"
[ -z "$via" ] || fallo "tras un rechazo, VIA_FIRMA_IMAGEN='$via' (debía quedar vacía)"
echo "OK: verificar_firma_imagen fija la vía y la reinicia en cada llamada"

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
L_LIBERAR="$(linea 'bash /opt/talveg/deploy/liberar-disco.sh < /dev/null')"
L_ESPACIO="$(linea 'exigir_espacio_para_recibir /var/tmp || exit 1')"
L_MKTEMP="$(linea 'DIR_IMAGEN="\$(mktemp -d /var/tmp/ci-deploy-imagen.XXXXXX)"')"
L_TRAP="$(linea "trap 'rm -rf \"\\\$DIR_IMAGEN\"' EXIT")"
L_RECIBIR="$(linea 'recibir_imagen_firmada "\$DIR_IMAGEN" || exit 1')"
L_VERIFICAR="$(linea 'verificar_firma_imagen "\$DIR_IMAGEN" "\$SHA" || exit 1')"
L_ESPACIO_CARGA="$(linea 'exigir_espacio_para_cargar "\$DIR_IMAGEN" || exit 1')"
L_POLITICA="$(linea 'exigir_politica_de_firma_en_destino /opt/talveg "\$SHA" || exit 1')"
L_RESOLVER="$(linea 'bash /opt/talveg/deploy/resolve-deploy-sha.sh /opt/talveg "\$SHA" < /dev/null')"
L_CARGAR="$(linea '    if ! cargar_imagen_verificada "\$DIR_IMAGEN" "\$SHA"; then')"
L_EXPORT="$(linea '    export IMAGEN_TAG="\$SHA"')"
L_UP="$(linea '    if ! bash /opt/talveg/deploy/relevo-app.sh desplegar "\$ENTORNO" "\$SHA" < /dev/null; then')"
for v in L_SHA L_LIBERAR L_ESPACIO L_MKTEMP L_TRAP L_RECIBIR L_VERIFICAR L_ESPACIO_CARGA L_POLITICA L_RESOLVER L_CARGAR L_EXPORT L_UP; do
    [ -n "${!v}" ] || fallo "no se localizó $v (línea exacta) en ci-deploy.sh"
done
ordenadas=(L_SHA L_LIBERAR L_ESPACIO L_MKTEMP L_TRAP L_RECIBIR L_VERIFICAR L_ESPACIO_CARGA L_POLITICA L_RESOLVER L_CARGAR L_EXPORT L_UP)
for (( k=1; k<${#ordenadas[@]}; k++ )); do
    a="${ordenadas[k-1]}"; b="${ordenadas[k]}"
    [ "${!a}" -lt "${!b}" ] || fallo "$a (${!a}) no va antes que $b (${!b})"
done
[ "$L_TRAP" -eq $(( L_MKTEMP + 1 )) ] || fallo "el trap de limpieza no va justo tras el mktemp"
if grep -nE 'docker compose .*[[:space:]]build([[:space:]]|$)' "$FICHERO_FUENTE" | grep -v '^[0-9]*:[[:space:]]*#'; then
    fallo "ci-deploy.sh vuelve a compilar en el VPS"
fi
echo "OK: SHA < liberar disco < espacio < mktemp+trap < recibir < verificar < espacio expandido < checkout < cargar < export < up --no-build; sin build en el VPS"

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
