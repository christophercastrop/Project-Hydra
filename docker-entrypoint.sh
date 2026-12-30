#!/bin/sh
set -e

# Inicio de la declaración Inbound 04. Solo el migrador del relevo recibe este
# montaje privado. Consumir antes de arrancar: si falla, repetir el inventario.
if [ "${1:-}" = --preparar-arranque ] && [ -d /run/talveg-relevo ]; then
  declaracion=sin_anteriores_al_corte_3:caemanager
  rmdir "/run/talveg-relevo/$declaracion" || exit 1
  export PGOPTIONS="${PGOPTIONS:-} -c talveg.inbound_04=$declaracion"
fi
# Fin de la declaración Inbound 04.

# El volumen persistente (/data) puede venir de antes de que la
# imagen empezara a correr como usuario no-root (P2 #25 de
# Project-Hydra-Negocio/MATURITY_REVIEW.md, ver también Project-Hydra-Negocio/tecnico/DEPLOY.md § 2). Sin este
# chown, dataprotection-keys/ y documentos/ quedan sin permiso de escritura
# para $APP_UID y el arranque falla en cascada: el keyring de DataProtection
# no se puede leer -> el antiforgery token no se puede cifrar/descifrar ->
# excepción sin capturar en cualquier página con formulario (incluido el
# login). Reproducido en producción el 2026-08-02.
#
# El chequeo de propietario antes de correr chown evita repetir un chown -R
# recursivo (potencialmente caro si documentos/ tiene muchos PDFs locales)
# en cada arranque una vez que el volumen ya quedó corregido.
if [ -d /data ]; then
  propietario_actual="$(stat -c '%u' /data)"
  if [ "$propietario_actual" != "$APP_UID" ]; then
    chown -R "$APP_UID":"$APP_UID" /data
  fi
fi

# Job efímero (REC-017/P39, ver docker-compose.*.yml servicio "migrador"):
# cuando el `command:` de Compose trae argumentos ($# > 0: "--preparar-arranque"
# desde P0-2, o un modo administrativo lanzado con `run --rm migrador <modo>`),
# se reenvían tal cual en vez del arranque normal de Kestrel — mismo chown y
# misma bajada de privilegios de arriba, porque la migración y la siembra
# (Program.cs) resuelven el mismo IDataProtectionProvider que el servidor y
# necesitan el mismo acceso a /data. El arranque normal (sin
# `command:`, $# = 0) no cambia.
if [ "$#" -gt 0 ]; then
  exec gosu "$APP_UID":"$APP_UID" dotnet CaeManager.Web.dll "$@"
fi

exec gosu "$APP_UID":"$APP_UID" dotnet CaeManager.Web.dll --urls "http://+:${PORT:-8080}"
