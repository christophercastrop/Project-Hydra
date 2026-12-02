#!/usr/bin/env bash
# Publica en $GITHUB_ENV dónde escucha el servicio `postgres` del job, para que
# los pasos siguientes no supongan el 5432 del host.
#
# Por qué (H9, 2026-12-01): los servicios de PostgreSQL publicaban `5432:5432`.
# En el runner propio de la ROG todas las distros de WSL2 comparten la red, y
# en ella vive el clúster de desarrollo compartido entre worktrees: un servicio
# del CI chocaría con él o, peor, los tests se conectarían a él. Y dos jobs a la
# vez en el mismo runner chocarían entre sí. Ahora el servicio publica `- 5432`
# (un puerto libre que elige Docker) y este guion lo deja en el entorno:
#   PGHOST / PGPORT       los leen psql y pg_isready sin tocar cada orden;
#   CAEMANAGER_TESTS_PG   la leen los tests de integración y E2E
#                         (BaseDatosPostgresDePruebas); sin ella usarían
#                         localhost:5432.
#
# Uso:
#   PUERTO_PG=${{ job.services.postgres.ports['5432'] }} bash scripts/ci-puerto-postgres.sh
#   bash scripts/ci-puerto-postgres.sh <id del contenedor>
# La segunda forma relee el puerto con `docker port`: tras un `docker restart`
# el puerto del host puede cambiar y el contexto `job` ya no se actualiza.
# Escribe el puerto, y solo el puerto, en la salida estándar.
set -euo pipefail

if [ $# -ge 1 ]; then
  # `docker port` da una línea por familia (0.0.0.0:N y [::]:N). sed se queda
  # con la primera sin cerrar la tubería antes de tiempo: con `head -n 1`,
  # pipefail podía tumbar el paso por SIGPIPE de docker.
  puerto=$(docker port "$1" 5432/tcp | sed -n '1s/.*://p')
else
  puerto="${PUERTO_PG:-}"
fi

case "$puerto" in
  '' | *[!0-9]*)
    echo "::error::No se pudo leer el puerto del servicio postgres (vale '$puerto')." >&2
    exit 1
    ;;
esac

{
  echo "PGHOST=localhost"
  echo "PGPORT=$puerto"
  echo "CAEMANAGER_TESTS_PG=Host=localhost;Port=$puerto;Username=postgres;Password=postgres"
} >> "$GITHUB_ENV"
echo "PostgreSQL del job en localhost:$puerto" >&2
echo "$puerto"
