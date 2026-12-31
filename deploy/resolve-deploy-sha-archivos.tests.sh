#!/bin/bash
# Cada destino es ancestro de main y conserva las dos llamadas del relevo.
# El único defecto está en el árbol Git, no en la copia de trabajo actual.
set -euo pipefail
aqui="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_ALLOW_PROTOCOL=file
git init -q -b main "$tmp"
cd "$tmp"
git config user.name pruebas
git config user.email pruebas@localhost
git remote add origin .
mkdir deploy
cp -r "$aqui"/{previa,bootstrap,comprobacion-previa.sh,volcado-logs.sh,relevo-app.sh,resolve-deploy-sha.sh} deploy/
git add deploy
git commit -qm completo
bueno="$(git rev-parse HEAD)"
vacio="$(git hash-object -w --stdin </dev/null)"
enlace="$(printf 'relevo-app.sh' | git hash-object -w --stdin)"
declare -a destinos=()
defectuoso() {
    git commit -qm "$1"
    destinos+=("$(git rev-parse HEAD)")
    git restore --source="$bueno" --staged -- deploy
}

git rm -q --cached deploy/volcado-logs.sh
defectuoso "sin el registro privado"
for archivo in comprobacion-previa.sh previa/generica.sql previa/corte-cuatro.sql bootstrap/comprobacion-previa.sql volcado-logs.sh; do
    # El índice permite modelar un enlace incluso sin soporte del sistema de ficheros.
    git update-index --add --cacheinfo "120000,$enlace,deploy/$archivo"
    defectuoso "enlace en $archivo"
    git update-index --add --cacheinfo "100644,$vacio,deploy/$archivo"
    defectuoso "vacío en $archivo"
done
git commit -qm restaurado
actual="$(git rev-parse HEAD)"
resolver() { bash "$aqui/resolve-deploy-sha.sh" "$tmp" "$1" >"$tmp/salida" 2>&1; }
resolver "$bueno"
[ "$(git rev-parse HEAD)" = "$bueno" ]
resolver "$actual"
for destino in "${destinos[@]}"; do
    if resolver "$destino"; then
        git log -1 --format='Se aceptó el destino %s' "$destino" >&2
        exit 1
    fi
    grep -Fq 'no conserva ambas comprobaciones' salida
    [ "$(git rev-parse HEAD)" = "$actual" ]
    git diff --quiet "$actual" -- deploy
done
echo 'El selector conserva el checkout ante archivos ausentes, vacíos o enlazados.'
