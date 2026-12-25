#!/bin/bash
# Comando forzado para la clave de deploy de GitHub Actions (ver
# /root/.ssh/authorized_keys en el VPS, entrada con "command=") — el cliente
# SSH nunca elige el comando real que corre aquí, solo el primer token que
# llega en $SSH_ORIGINAL_COMMAND: "staging"/"produccion" (con el SHA exacto a
# desplegar como segundo token) o "secretos" (sin segundo token — REC-014/P37,
# ver la función actualizar_secretos_produccion más abajo) o
# "muestreo-memoria <segundos> <intervalo>" (solo lectura, REC-196/P33, ver
# muestreo_memoria más abajo: no toma el cerrojo ni toca nada). Si esta clave
# privada se filtrara, el máximo que permite es forzar el redeploy de un
# commit que YA es ancestro real de main en GitHub (resolve-deploy-sha.sh lo
# exige) con la imagen que el workflow deploy.yml de main firmó para ESE
# commit (verificar_firma_imagen, más abajo), o sobrescribir en `.env` solo las
# claves de la lista blanca CLAVES_PERMITIDAS_SECRETOS_PRODUCCION (más abajo) —
# nunca una shell arbitraria, una imagen que no salga de ese workflow, un
# commit fuera de esa historia, ni la lectura de un secreto ya guardado (el
# mecanismo solo escribe), ni una clave fuera de esa lista.
#
# Desde el incidente del 2026-09-22 el VPS NO compila: "staging"/"produccion"
# reciben por stdin la imagen que el runner de GitHub Actions construyó y
# firmó (ver recibir_imagen_firmada). El build en esta máquina de 4 GB, con
# los dos stacks sirviendo, dejaba al kernel sin memoria de forma repetida
# (csc muerto por OOM) y, en uno de esos episodios, la renovación DHCP de
# eth0 no pudo fijar su ruta: la IPv4 caducó 24 h después y producción y
# staging quedaron inaccesibles unas 17 h.
#
# El SHA es obligatorio: nunca se despliega "lo que haya en main ahora
# mismo". Es el commit exacto que el workflow de GitHub Actions resolvió al
# dispararse, aunque la aprobación manual de producción tarde horas y main
# haya avanzado mientras tanto (incidente 2026-08-26 con
# `git merge --ff-only origin/main`, ver deploy/resolve-deploy-sha.sh).
#
# LIMITACIÓN CONOCIDA, no un defecto: un cambio a ESTE fichero tarda un
# despliegue en surtir efecto. SSH ejecuta la copia que ya hay en disco en
# /opt/talveg antes de que el checkout de más abajo la actualice — el
# guion que orquesta el checkout tiene que existir ya, coherente, antes de
# poder correr el checkout que lo trae al día. Así que el primer despliegue
# tras tocar ci-deploy.sh sigue ejecutando la versión ANTERIOR (completa y
# sin corromper, gracias al main() de más abajo — eso es lo que este
# fichero sí garantiza) y es el SEGUNDO despliegue el que ya corre con el
# cambio. Visto de verdad: el diagnóstico que #376 añadió aquí no apareció
# en el primer run tras mergearse, pese a estar ya en main. Cerrarlo del
# todo exigiría que el comando forzado de authorized_keys hiciera un
# bootstrap mínimo (fetch + checkout) y luego un exec de la copia ya
# actualizada — eso es configuración del VPS, no código versionado en este
# repositorio, así que queda pendiente de decisión.
set -euo pipefail

# Todo el cuerpo va dentro de una función, llamada al final, para que bash lo
# parsee entero ANTES de ejecutar la primera línea. Sin esto, este script se
# auto-modifica en pleno vuelo: resolve-deploy-sha.sh (más abajo) hace un
# `git checkout --detach` sobre /opt/talveg, que es el propio checkout donde
# vive este fichero — y es LA COPIA EN DISCO del VPS la que se ejecuta (ver
# el comentario del "comando forzado" de arriba), no la del runner. bash lee
# el script por bloques con un offset de bytes, no lo bufferiza entero de
# entrada: si el fichero cambia de tamaño a mitad de ejecución, el offset
# sigue avanzando sobre el contenido NUEVO y puede ejecutar un híbrido sin
# sentido o cortar una sentencia por la mitad, sin que nada lo señale. Hoy
# solo se detectó un diagnóstico que tardó un despliegue entero en surtir
# efecto (el volcado de logs de más abajo, auditoría de colas 2026-08-30);
# con otro cambio podría ejecutar basura sobre el VPS. Definir una función
# fuerza a bash a leer hasta la llave de cierre antes de poder llamarla, así
# que en el momento en que `main` empieza a correr el fichero ya está
# parseado entero y da igual que cambie en disco a partir de ahí.

# D6 (decisión del propietario, 2026-09-19): una capacidad por clave SSH, fijada
# del lado del servidor. Hasta ahora había UNA clave (secreto de repositorio) que
# aceptaba los cuatro modos: la aprobación de `environment: produccion` no
# protegía la clave, y cualquier workflow de main podía desplegar a producción.
# Ahora cada clave lleva en /root/.ssh/authorized_keys su propio argumento en el
# comando forzado, y ESE argumento —que el cliente SSH no controla— decide qué
# modos admite esta invocación:
#
#   command="/opt/talveg/deploy/ci-deploy.sh --clave staging"     -> staging, muestreo-memoria
#   command="/opt/talveg/deploy/ci-deploy.sh --clave produccion"  -> produccion, secretos
#
# Sin argumentos (la clave única de hoy) se comporta como siempre: es el MODO DE
# COMPATIBILIDAD que mantiene vivo el despliegue mientras las dos claves nuevas
# no están instaladas. Se retira cuando la clave antigua deja de estar en
# authorized_keys y VPS_SSH_KEY sale de GitHub (RUNBOOK-CLAVES-SSH-D6-P32, último
# paso): entonces se borra MODOS_SIN_ARGUMENTO y la rama `0)` de
# modos_permitidos_por_clave, y un `ci-deploy.sh` sin `--clave` pasa a
# rechazarse. Cualquier otra forma de argumentos se rechaza (falla cerrado):
# una errata en authorized_keys nunca amplía los permisos de la clave.
# `muestreo-memoria` lo implementa #741 (REC-196/P33); mientras esa PR no esté en
# main, el `case` de main() lo rechaza con «Entorno no permitido» aunque la
# guarda lo deje pasar, así que no hay capacidad real que abusar. Se declara ya
# aquí para que #741 no tenga que tocar esta lista de seguridad al entrar
# (revisión de Codex: aceptada la observación, mantenida la lista).
MODOS_CLAVE_STAGING="staging muestreo-memoria"
MODOS_CLAVE_PRODUCCION="produccion secretos"
MODOS_SIN_ARGUMENTO="staging produccion secretos muestreo-memoria"

# Imprime la lista de modos que admite la invocación con estos argumentos
# (los de `ci-deploy.sh`, no los del cliente SSH) o devuelve 1 si no son una
# forma reconocida.
modos_permitidos_por_clave() {
    case "$#" in
        0) echo "$MODOS_SIN_ARGUMENTO" ;;
        2)
            [ "$1" = "--clave" ] || return 1
            case "$2" in
                staging)    echo "$MODOS_CLAVE_STAGING" ;;
                produccion) echo "$MODOS_CLAVE_PRODUCCION" ;;
                *)          return 1 ;;
            esac
            ;;
        *) return 1 ;;
    esac
}

# Primer token de SSH_ORIGINAL_COMMAND (leído igual que main) contra la
# capacidad de la clave. Recibe los argumentos de `ci-deploy.sh`. Devuelve 1
# —con mensaje— si el modo no está entre los de la clave: sin efectos secundarios,
# se llama antes del cerrojo, del checkout y de cualquier otra cosa.
exigir_modo_permitido_para_clave() {
    local modo permitidos candidato
    read -r modo _ <<< "${SSH_ORIGINAL_COMMAND:-}"
    if ! permitidos="$(modos_permitidos_por_clave "$@")"; then
        echo "Argumentos del comando forzado no válidos ($*): se espera nada o '--clave staging|produccion' — revisa authorized_keys." >&2
        return 1
    fi
    for candidato in $permitidos; do
        if [ "$candidato" = "$modo" ]; then
            return 0
        fi
    done
    case " $MODOS_SIN_ARGUMENTO " in
        *" $modo "*)
            echo "Modo '$modo' no permitido para esta clave ('$*' admite: $permitidos)." >&2
            ;;
        *)
            echo "Entorno no permitido: '${modo:-<vacio>}'" >&2
            ;;
    esac
    return 1
}

# REC-014/P37 (transición documentada, opción "secretos de GitHub inyectados
# en el despliegue"): actualiza en `.env` SOLO las claves que llegan por
# stdin, dejando cualquier otra línea del fichero intacta. Vive en su propia
# función, definida aquí y llamada desde el `case` de `main` — no toca
# staging (fuera del alcance decidido: `.env.staging` se sigue gestionando a
# mano mientras dure la transición) ni el flujo de build/deploy.
#
# Diseño obligado por cómo GitHub separa la aprobación de producción
# (`aprobacion-produccion`, el único job de .github/workflows/deploy.yml con
# `environment: produccion`, que es lo único que le da acceso a estos
# secretos) del job que ejecuta el despliegue real (`produccion`, sin
# `environment:` a propósito — ver el comentario "Por qué producción depende
# de staging" de ese fichero). Meter los secretos en la salida de un job para
# pasárselos al siguiente NO es seguro (GitHub: "job outputs are not masked
# and are not encrypted"), así que quien tiene los secretos ("aprobacion-
# produccion") es quien llama a ESTE modo, en un segundo SSH separado del que
# dispara el despliegue — nunca el mismo job que hace `docker load`/`up`,
# para no reintroducir el problema que DEC-39/40 resolvió separando la
# aprobación (cancelable) de la ejecución (no cancelable a medias).
# Lista blanca de claves que este modo admite escribir — DEFENSA EN
# PROFUNDIDAD frente a la clave SSH filtrada (revisión adversarial de Codex):
# sin ella, cualquiera que consiguiera la clave privada podía mandar
# "secretos" con `ConnectionStrings__CaeManagerDbRuntime=` (vacío) o
# `Rls__PermitirIdentidadAdministrativaInsegura=true` y, en el siguiente
# redeploy de un commit ya legítimo, dejar a producción sirviendo tráfico sin
# RLS — sin que el "solo escribe" del comentario de cabecera fuera cierto de
# verdad. Esta lista es la ÚNICA fuente de qué claves puede tocar este
# mecanismo; debe coincidir con lo que .github/workflows/deploy.yml envía
# (hoy no incluye ninguna credencial de PostgreSQL — ver el comentario de
# más abajo sobre por qué).
CLAVES_PERMITIDAS_SECRETOS_PRODUCCION="
AdministradorInicial__Contrasena
Anthropic__ApiKey
Smtp__Contrasena
AzureAd__ClientSecret
Integraciones__Microsoft365__ClientSecret
Integraciones__WhatsApp__AppSecret
Integraciones__WhatsApp__VerifyToken
Serilog__Seq__ApiKey
Stripe__ApiKey
Stripe__WebhookSecret
"
# Stripe (P18, decisiones del 2026-09-19): hasta este cambio NINGÚN fichero de
# deploy/ ni de .github/ nombraba Stripe, y la aplicación lee `Stripe:ApiKey` y
# `Stripe:WebhookSecret` de la configuración (StripeOptions). Como los servicios
# de los compose cargan `env_file: .env`, la única forma de que producción las
# tuviera era una línea escrita a mano en el `.env` del VPS — fuera de cualquier
# pipeline, sin rastro y sin rotación. Entran en la lista para poder sustituir
# esa edición manual por la inyección de REC-014, igual que el resto. Siguen
# siendo un no-op mientras el propietario no las cargue en el environment
# `produccion` de GitHub (agregar() omite los valores vacíos).
#
# Forma exigida a cada una (forma_valida_secreto, más abajo): la clave de API,
# SOLO rk_live_ (decisión D9 del propietario, 2026-09-19: clave restringida de
# solo lectura sobre Subscriptions; un sk_live_ con poder de cobro o una clave de
# prueba no entran por aquí); el secreto de firma del webhook, whsec_. Es defensa
# contra pegar un valor en la variable equivocada, no una comprobación de que la
# clave sea válida ni de que tenga solo permisos de lectura (eso lo fija Stripe).
#
# POSTGRES_PASSWORD y ConnectionStrings__CaeManagerDbRuntime NO están en la
# lista, a propósito (segundo hallazgo de la revisión de Codex): ambas son
# contraseñas de un ROL de PostgreSQL, y este mecanismo solo sabe escribir
# `.env` — nunca ejecuta un `ALTER ROLE` contra la base de datos. El volumen
# de `db` persiste entre despliegues, así que `POSTGRES_PASSWORD` en el
# compose solo inicializa la contraseña la PRIMERA vez que arranca ese
# clúster (comportamiento de la imagen oficial de postgres, no de este
# guion); cambiarla después en `.env` sin haber cambiado antes la del propio
# rol en PostgreSQL deja al `app`/`migrador` del SIGUIENTE despliegue con una
# contraseña que PostgreSQL rechaza — caída del stack entero, no solo de la
# clave que se quiso rotar. `ConnectionStrings__CaeManagerDbRuntime` depende
# del mismo orden (Project-Hydra-Negocio/tecnico/RUNBOOK-RLS.md, repositorio de negocio: primero
# `ALTER ROLE cae_app_runtime ... PASSWORD`, luego el `.env`) y aquí, a
# diferencia de una edición manual por SSH, la escritura en `.env` queda
# desacoplada en el tiempo del momento en que el propietario carga el
# secreto — puede aplicarse en un despliegue disparado por el PR de otra
# persona, sin que nadie esté mirando ese log en concreto. Rotar cualquiera
# de las dos con este pipeline es un incremento propio, con un paso
# autenticado que haga el `ALTER ROLE` de forma atómica junto con la
# escritura — no una ampliación de la lista blanca de arriba.

# Forma mínima de los secretos con prefijo reconocible (ver el comentario de
# CLAVES_PERMITIDAS_SECRETOS_PRODUCCION). Devuelve 0 si la clave no tiene una
# forma exigida. NUNCA imprime el valor: quien la llama solo nombra la clave.
forma_valida_secreto() {
    local clave="$1" valor="$2"
    case "$clave" in
        Stripe__ApiKey)
            case "$valor" in
                rk_live_?*) return 0 ;;
                *) return 1 ;;
            esac
            ;;
        Stripe__WebhookSecret)
            case "$valor" in
                whsec_?*) return 0 ;;
                *) return 1 ;;
            esac
            ;;
        *) return 0 ;;
    esac
}

actualizar_secretos_produccion() {
    # Sin bytes en stdin —el caso de hoy, mientras el propietario no cargue
    # ningún secreto en el entorno `produccion` de GitHub— esto es un no-op
    # exacto: ni siquiera se reescribe `.env` con el mismo contenido. Es la
    # condición que hace que "el pipeline siga funcionando mientras los
    # valores no estén cargados" sea literalmente cierto, no solo la
    # intención.
    local recibido
    recibido="$(cat)"
    if [ -z "$recibido" ]; then
        echo "Sin secretos que actualizar (ninguno cargado todavía en el entorno 'produccion' de GitHub) — .env sin tocar." >&2
        return 0
    fi

    # Rechazo TOTAL y ruidoso ante cualquier clave fuera de la lista blanca, O
    # ante cualquier VALOR con un carácter que el formato dotenv de Compose
    # no representa sin ambigüedad — nunca aplicar las buenas y descartar en
    # silencio la mala: eso escondería justo el caso que importa detectar
    # (un despliegue con la lista de deploy.yml y la de aquí ya
    # desincronizadas, o un intento real de inyección). `.env` no se toca en
    # absoluto si algo no encaja.
    #
    # Los caracteres prohibidos, y por qué (los tres primeros, hallazgos
    # sucesivos de la revisión de Codex sobre versiones anteriores de este
    # mismo mecanismo — docs.docker.com/reference/compose-file/services/#env_file-format):
    #   - ' (comilla simple): es el propio delimitador que usa esc() de abajo.
    #   - $ : un valor SIN comillas o con comillas DOBLES sufre la misma
    #     interpolación ${VAR}/$VAR que el resto del fichero Compose — y
    #     escribir SIEMPRE con comillas simples (más abajo) es precisamente
    #     lo que evita tener que decidir cuál de los dos modos aplica aquí.
    #   - \ (barra invertida): en comillas simples NO es un carácter de
    #     escape salvo justo delante de una comilla (`\'`) — así que un valor
    #     que TERMINE en \ hace que esc() escriba `...\'` y el intérprete lo
    #     lee como "comilla escapada", nunca como el cierre de la cadena: el
    #     resto del fichero .env queda sin parsear. No hay forma de
    #     representar una \ suelta sin esta ambigüedad con el único mecanismo
    #     de escape que el formato documenta (dobla la barra según el hallazgo
    #     anterior, y el problema solo se desplaza: sigue quedando una \
    #     pegada al cierre en cuanto el número de barras finales es impar).
    #   - " y ` : no hacen falta en ninguno de los secretos reales de la
    #     lista blanca; se excluyen por prudencia en vez de auditar su
    #     interacción exacta con comillas simples.
    #   - Cualquier carácter no imprimible (control, salto de línea): ya lo
    #     rechaza `agregar()` en deploy.yml para saltos de línea, pero aquí
    #     se comprueba también, sin asumir que el llamante es siempre ese.
    #
    # Los secretos reales de la lista blanca son API keys, contraseñas y
    # tokens generados — nada de esto les hace falta, y regenerarlos sin
    # estos caracteres es trivial. Preferible negarse alto y claro a
    # perseguir el siguiente caso de escape ambiguo del formato.
    # El bucle lee de un `printf` del propio Bash, no de `<<<`: si Bash no
    # pudiera crear el fichero temporal del here-string (disco lleno), el bucle
    # no correría, ninguna línea se validaría y el awk de abajo las escribiría
    # igual en el .env (revisión Codex de #2106, ronda 2). `vueltas` cierra el
    # resto del hueco: si el bucle no llegó a leer nada, no se escribe nada.
    local linea clave valor vueltas=0
    while IFS= read -r linea; do
        vueltas=$((vueltas + 1))
        [ -n "$linea" ] || continue
        clave="${linea%%=*}"
        valor="${linea#*=}"
        case "$CLAVES_PERMITIDAS_SECRETOS_PRODUCCION" in
            *$'\n'"$clave"$'\n'*) ;;
            *)
                echo "::error::clave no permitida en 'secretos': '$clave' — .env sin tocar. Revisa CLAVES_PERMITIDAS_SECRETOS_PRODUCCION en ci-deploy.sh." >&2
                return 1
                ;;
        esac
        case "$valor" in
            *[\'\"\`\\\$]*)
                echo "::error::el valor de '$clave' contiene un carácter no admitido (', \", \`, \\ o \$) — .env sin tocar." >&2
                return 1
                ;;
        esac
        if [[ "$valor" =~ [^[:print:]] ]]; then
            echo "::error::el valor de '$clave' contiene un carácter no imprimible — .env sin tocar." >&2
            return 1
        fi
        # Solo se nombra la CLAVE en el error, nunca el valor: este mensaje llega
        # al log público de GitHub Actions.
        if ! forma_valida_secreto "$clave" "$valor"; then
            echo "::error::el valor de '$clave' no tiene la forma esperada (Stripe__ApiKey: rk_live_…, clave restringida de solo lectura — D9; Stripe__WebhookSecret: whsec_…) — ¿pegado en la variable equivocada? .env sin tocar." >&2
            return 1
        fi
    done < <(printf '%s\n' "$recibido")
    if [ "$vueltas" -eq 0 ]; then
        echo "::error::no se pudo leer la lista de secretos recibida para validarla — .env sin tocar." >&2
        return 1
    fi

    # FICHERO_ENV_SECRETOS_PRODUCCION solo existe para que
    # deploy/ci-deploy-secretos.tests.sh pueda hacer `source` de ESTE
    # fichero y ejercitar la función real contra un directorio temporal, en
    # vez de mantener una copia aparte que podía desincronizarse en silencio
    # (hallazgo de Codex). En el VPS nunca se define, así que el
    # comportamiento real no cambia: sigue siendo siempre la misma ruta fija.
    local fichero_env="${FICHERO_ENV_SECRETOS_PRODUCCION:-/opt/talveg/deploy/local/.env}"
    # El .env real es un prerrequisito ya documentado en docker-compose.
    # produccion.yml ("cp .env.example .env") para cualquier despliegue que
    # funcione; si no existe, algo más básico que este mecanismo está roto —
    # se crea vacío para que el upsert de abajo tenga algo que leer, en vez
    # de fallar con un error de awk que no dice nada del problema real.
    [ -f "$fichero_env" ] || : > "$fichero_env"

    local fichero_nuevo
    fichero_nuevo="$(mktemp "$(dirname "$fichero_env")/.env.nuevo.XXXXXX")"
    # Sin este trap, un fallo de awk (p. ej. disco lleno — ya pasó en este
    # VPS el 2026-08-26 y el 2026-08-29, ver liberar-disco.sh) deja el
    # temporal huérfano con secretos parciales en /opt/talveg/deploy/local/,
    # y en el modo "secretos" nunca se limpia solo: esta rama corta antes de
    # liberar-disco.sh a propósito (no construye ni toca el disco), así que
    # ningún otro paso del pipeline lo recoge después (hallazgo revisado
    # tras la fusión de REC-014/P37, PR #707).
    #
    # `trap ... RETURN` en bash NO es local a esta función pese a que
    # `fichero_nuevo` sí lo es (medido con bash 5.3.15, corrección de un
    # hallazgo previo de esta misma PR que afirmaba lo contrario): el trap
    # queda instalado GLOBALMENTE tras el primer `return`, y vuelve a
    # dispararse en el retorno de cualquier función posterior que "herede"
    # el rastreo (no ocurre con una llamada de función normal, pero SÍ con
    # cualquier `source`/`.` posterior en el mismo proceso) — y en ese
    # disparo tardío, `fichero_nuevo` ya no es la variable local de ESTA
    # invocación, así que bajo `set -u` aborta con "unbound variable". Hoy
    # nada llama a `source`/`.` después de esta función en el mismo
    # proceso, así que no rompe nada — pero es una trampa latente si el
    # guion evoluciona. `trap - RETURN` al final del propio trap lo
    # desarma después de ejecutarse una vez, dejando el proceso limpio para
    # cualquier `source` posterior. Ver deploy/ci-deploy-secretos.tests.sh,
    # caso 11 (control positivo: falla sin el desarme).
    trap 'rm -f "$fichero_nuevo"; trap - RETURN' RETURN

    # El "upsert" es por CLAVE, no una sustitución de texto: sustituye la
    # línea de cada clave recibida si ya existe en el .env real, la añade al
    # final si no existía, y deja intacta cualquier otra línea —incluida
    # cualquier clave que el propietario siga gestionando a mano mientras
    # dure la transición—. `index($0,"=")` corta en el PRIMER "=", no con una
    # expresión regular, así que un valor con "=" dentro (una cadena de
    # conexión, p. ej. ConnectionStrings__CaeManagerDbRuntime) no se trunca.
    # Los valores nunca se imprimen fuera del propio fichero de salida.
    #
    # esc() entrecomilla SIEMPRE cada valor con comillas simples (hallazgo de
    # Codex): docs.docker.com/reference/compose-file/services/#env_file-format
    # dice explícitamente que un valor SIN comillas (o con comillas dobles)
    # de un `env_file` sufre la MISMA interpolación `${VAR}`/`$VAR` que el
    # resto del fichero Compose — con comillas simples, "se usan literales".
    # Sin esto, un secreto que por azar contuviera un "$" seguido de algo que
    # pareciera nombre de variable (p. ej. una contraseña generada
    # "abc$HOME123") llegaría alterado o truncado a `app`/`caddy` (los dos
    # servicios con `env_file: .env`) — no un fallo de arranque ruidoso, sino
    # una credencial equivocada en silencio.
    #
    # Sin escapado dentro de esc(), a propósito: la validación de arriba ya
    # rechazó el envío ENTERO si algún valor llevaba comilla simple, comilla
    # doble, acento grave, "$" o una barra invertida — precisamente los
    # caracteres cuyo escape en el formato dotenv de comillas simples resultó
    # ser ambiguo (dos hallazgos sucesivos de Codex: duplicar la barra
    # invertida altera un valor real, y una barra invertida FINAL antes del
    # cierre se confunde con "comilla escapada" y deja el resto de `.env` sin
    # parsear). Sin esos caracteres en el valor, entrecomillar con comillas
    # simples sin más ya es literal y no necesita ningún escape.
    awk -F= '
        function esc(v) { return "'"'"'" v "'"'"'" }
        NR==FNR {
            if ($1 != "") {
                clave=$1
                valor[clave]=substr($0, index($0,"=")+1)
                vista[clave]=0
            }
            next
        }
        {
            clave=$1
            if (($0 ~ /^[A-Za-z_][A-Za-z0-9_]*=/) && (clave in valor)) {
                print clave "=" esc(valor[clave])
                vista[clave]=1
            } else {
                print
            }
        }
        END {
            for (k in valor) if (!vista[k]) print k "=" esc(valor[k])
        }
    ' <(printf '%s\n' "$recibido") "$fichero_env" > "$fichero_nuevo"

    # Comprobación de cordura antes de sustituir el .env real: el upsert de
    # arriba solo sustituye u añade líneas, nunca quita ninguna, así que el
    # nuevo fichero nunca puede tener MENOS líneas que el original. Si las
    # tiene, algo escribió una salida incompleta (p. ej. el disco se llenó
    # DURANTE el propio `awk`, sin que su código de salida lo reflejara) y
    # `set -e` no lo habría detenido — se corta aquí en vez de mover un .env
    # truncado sobre el real.
    local lineas_antes lineas_despues
    lineas_antes="$(wc -l < "$fichero_env")"
    lineas_despues="$(wc -l < "$fichero_nuevo")"
    if [ "$lineas_despues" -lt "$lineas_antes" ]; then
        echo "::error::el .env generado tiene menos líneas ($lineas_despues) que el original ($lineas_antes) — probable escritura incompleta. .env real sin tocar." >&2
        return 1
    fi

    chmod 600 "$fichero_nuevo"
    mv "$fichero_nuevo" "$fichero_env"
    echo "Secretos de producción actualizados en .env (REC-014/P37) — valores no impresos en ningún log." >&2
}

# Diagnóstico de solo lectura para REC-198/P33 (techo de memoria): ambos
# docker-compose.*.yml solo fijan un `mem_limit` con valor en el servicio "app" —
# db/caddy/seq lo llevan parametrizado (LIMITE_MEMORIA_DB/_CADDY/_SEQ) y sin
# techo mientras la variable no esté en el .env, 8 contenedores compartiendo
# la misma máquina de 4 GB entre staging y producción — y decidir un límite
# sin medir el consumo real puede fijarlo demasiado bajo y provocar un OOM
# del propio contenedor en producción. La clave SSH de CI solo puede
# ejecutar el comando forzado ya permitido ("staging"/"produccion $SHA");
# un modo nuevo de solo lectura NO exigiría tocar authorized_keys ("secretos"
# entró así, #707: el comando forzado pasa el primer token a este guion; el
# modo "muestreo-memoria" de más abajo lo hace), pero este diagnóstico se
# escribió antes de comprobarlo. En vez de un modo aparte, vive DENTRO del comando ya permitido, se llama
# desde volcar_diagnostico_si_falla (dentro de main(), más abajo) tras un
# despliegue sano, y corre automáticamente en cada despliegue real (nunca
# en un modo aparte): no escribe nada, no toca `.env`, no cambia ningún
# contenedor — solo imprime a stdout, que ya llega tal cual al log de
# GitHub Actions del paso SSH. Definida en el ámbito global (no dentro de
# main(), pese a que solo se llama desde ahí) para que
# ci-deploy-diagnostico-memoria.tests.sh pueda invocarla tras un `source`
# simple, igual que actualizar_secretos_produccion — main() nunca se
# invoca al hacer `source` (ver la guarda de BASH_SOURCE al final de este
# fichero), así que una función anidada dentro de main() no sería visible
# para un test que no ejecute main() entero.
volcar_diagnostico_memoria() {
    echo "=== Diagnóstico de memoria (REC-198/P33) ==="
    free -h
    docker stats --no-stream --format 'table {{.Name}}\t{{.MemUsage}}\t{{.MemPerc}}'
    volcar_contadores_memoria_host "tras el despliegue"
}

# Contadores de memoria del HOST, acumulados desde el arranque: PSI
# (/proc/pressure/memory, microsegundos de espera por memoria) y, de
# /proc/vmstat, `oom_kill` (veces que el OOM killer actuó en la máquina,
# sea contra el contenedor que sea) y los de recuperación directa. Se
# vuelcan antes del despliegue, tras cargar la imagen y tras el `up`: la resta
# entre dos puntos dice si cargarla (con el stack ya sirviendo) provocó
# esperas o una muerte por OOM, cosa que ni `free` ni `docker stats` ven. Solo
# lectura; RAIZ_PROC existe solo para que el test apunte a un /proc falso.
volcar_contadores_memoria_host() {
    local etapa="$1" raiz="${RAIZ_PROC:-/proc}"
    echo "--- Contadores de memoria del host (${etapa}) ---"
    if [ -r "$raiz/pressure/memory" ]; then
        tr '\n' ' ' < "$raiz/pressure/memory" || true
        echo
    else
        echo "(sin PSI en $raiz/pressure/memory)"
    fi
    if [ -r "$raiz/vmstat" ]; then
        { grep -E '^(oom_kill|allocstall_normal|allocstall_movable|pgmajfault|pswpout) ' "$raiz/vmstat" | tr '\n' ' '; } || true
        echo
    fi
    if [ -r "$raiz/uptime" ]; then
        echo "uptime_s: $(cut -d' ' -f1 "$raiz/uptime" || true)"
    fi
    return 0
}

# Lectura de solo lectura del cgroup de cada contenedor `caemanager-*`
# (arranque, reinicios, `memory.peak`/`memory.current`/`memory.events`...),
# compartida por el volcado previo al despliegue y por el modo
# "muestreo-memoria". El primer argumento es el techo, en segundos, de CADA
# llamada a docker (20 por defecto). El segundo, opcional, es un plazo absoluto
# en $SECONDS: pasado, no se empieza otro contenedor y ninguna llamada dura más
# de lo que queda hasta él (así el modo de muestreo no rebasa su duración).
volcar_cgroup_contenedores() {
    local limite="${1:-20}" plazo="${2:-0}" contenedor restante lista ps_ok=0 nombres leidos=0 total
    # Resultado para quien llama (sin subshell): cuántos contenedores se leyeron
    # entera y cuántos había. "?" = no se pudo ni listar (docker ps sin respuesta o
    # plazo agotado antes de empezar): NO es lo mismo que "0 de 0".
    VOLCADO_LEIDOS=0; VOLCADO_TOTAL="?"
    _limite_restante() {
        [ "$plazo" -gt 0 ] || return 0
        restante=$(( plazo - $(reloj) ))
        [ "$restante" -gt 0 ] || return 1
        [ "$restante" -lt "$limite" ] && limite="$restante"
        return 0
    }
    _limite_restante || { echo "(volcado no iniciado: agotado el plazo del muestreo)"; return 0; }
    lista="$(timeout "$limite" docker ps --format '{{.Names}}' 2>/dev/null)" && ps_ok=1
    nombres="$(printf '%s\n' "$lista" | grep '^caemanager-' || true)"
    if [ "$ps_ok" -eq 1 ]; then
        total=0; [ -z "$nombres" ] || total="$(printf '%s\n' "$nombres" | wc -l | tr -d ' ')"
        VOLCADO_TOTAL="$total"
    else
        echo "(docker ps sin respuesta: no se sabe qué contenedores hay)"
    fi
    for contenedor in $nombres; do
        _limite_restante || { echo "(volcado cortado: agotado el plazo del muestreo)"; break; }
        echo "--- ${contenedor} ---"
        timeout "$limite" docker inspect --format 'iniciado={{.State.StartedAt}} reinicios={{.RestartCount}} oom_docker={{.State.OOMKilled}}' "$contenedor" 2>/dev/null || true
        # El inspect pudo consumir el plazo: el límite del exec se recalcula.
        _limite_restante || { echo "(volcado cortado: agotado el plazo del muestreo)"; break; }
        # Solo cuenta como leído si el exec leyó el PICO (memory.peak en cgroup v2,
        # memory/memory.max_usage_in_bytes en v1): terminar en 0 sin haber leído
        # nada no es una lectura, y `volcado_final=n/n` no puede afirmarlo.
        if timeout "$limite" docker exec "$contenedor" sh -c '
            pico=0
            for f in /sys/fs/cgroup/memory.peak /sys/fs/cgroup/memory.current /sys/fs/cgroup/memory.max \
                     /sys/fs/cgroup/memory.events \
                     /sys/fs/cgroup/memory/memory.max_usage_in_bytes /sys/fs/cgroup/memory/memory.usage_in_bytes \
                     /sys/fs/cgroup/memory/memory.limit_in_bytes; do
                if [ -r "$f" ]; then
                    printf "%s: " "${f#/sys/fs/cgroup/}"; tr "\n" " " < "$f"; echo
                    case "$f" in */memory.peak|*/memory.max_usage_in_bytes) pico=1 ;; esac
                fi
            done
            if [ -r /sys/fs/cgroup/memory.stat ]; then
                grep -E "^(anon|file|shmem|file_mapped) " /sys/fs/cgroup/memory.stat | tr "\n" " "; echo
            fi
            [ "$pico" = 1 ]
        ' 2>/dev/null; then
            leidos=$(( leidos + 1 ))
        else
            echo "(sin lectura de cgroup en ${contenedor}: ni memory.peak ni max_usage_in_bytes legibles, o docker exec falló)"
        fi
    done
    VOLCADO_LEIDOS="$leidos"
}

# Segundo volcado de solo lectura para REC-196/REC-198 (techos de memoria):
# el de arriba corre DESPUÉS del `up -d`, con el contenedor recién creado, y
# solo mide el reposo. Este corre ANTES de cargar la imagen y del `up`, cuando los
# contenedores que el despliegue va a reemplazar llevan horas sirviendo
# tráfico real, y lee de su cgroup lo que docker stats no da: `memory.peak`
# (o `memory.max_usage_in_bytes` en cgroup v1), el pico de TODA su vida, y
# `memory.events` (contador `oom_kill`). Es el pico bajo la carga que de
# verdad hubo, sin generar ninguna. No escribe nada ni toca `.env`: `docker
# exec` solo ejecuta `cat`/`grep` dentro del contenedor. Cada lectura tiene
# techo de tiempo y ninguna puede tumbar el despliegue (`set -e` está activo:
# todo lleva `|| true` o equivalente).
volcar_pico_memoria_previo() {
    echo "=== Memoria ANTES del despliegue (REC-196/P33): pico de vida de los contenedores que se van a reemplazar ==="
    free -m || true
    volcar_contadores_memoria_host "antes del despliegue"
    timeout 20 docker stats --no-stream --format 'table {{.Name}}\t{{.MemUsage}}\t{{.MemPerc}}' || true
    volcar_cgroup_contenedores 20
}

# Modo "muestreo-memoria <segundos> <intervalo>" (REC-196/P33, decisión D2 del
# propietario, 2026-09-19): muestrea la memoria MIENTRAS otra cosa (la carga
# k6 contra staging del workflow carga-staging.yml) aprieta el servidor, en
# vez de una foto por despliegue. Solo lectura por construcción: `free`,
# `docker stats --no-stream`, `docker ps/inspect` y un `docker exec` que solo
# hace `cat`/`grep` de ficheros del cgroup — nada de compose, build, up, ni
# ningún argumento libre del cliente. Como el comando forzado de
# authorized_keys pasa a este guion el primer token de SSH_ORIGINAL_COMMAND
# (así entró "secretos", #707, sin tocar authorized_keys), no hace falta
# cambiar el acceso al servidor: solo desplegar este fichero (y, por la
# limitación conocida de la cabecera, tarda dos despliegues en surtir efecto).
#
# Límites duros, fijados aquí y no elegibles por el cliente:
MUESTREO_DURACION_MIN=10
MUESTREO_DURACION_MAX=420
MUESTREO_INTERVALO_MIN=2
MUESTREO_INTERVALO_MAX=60

# Valida la orden ENTERA (no solo el primer token) contra una expresión
# anclada y comprueba los rangos. Imprime "<duracion> <intervalo>" o devuelve
# 1: cualquier token extra, `;`, salto de línea, signo o cero a la izquierda
# de más no casa. `10#` evita que "08" se lea como octal.
validar_orden_muestreo() {
    local orden="$1" re='^muestreo-memoria ([0-9]{1,3}) ([0-9]{1,2})$' duracion intervalo
    [[ "$orden" =~ $re ]] || return 1
    duracion=$((10#${BASH_REMATCH[1]}))
    intervalo=$((10#${BASH_REMATCH[2]}))
    (( duracion >= MUESTREO_DURACION_MIN && duracion <= MUESTREO_DURACION_MAX )) || return 1
    (( intervalo >= MUESTREO_INTERVALO_MIN && intervalo <= MUESTREO_INTERVALO_MAX )) || return 1
    (( intervalo <= duracion )) || return 1
    echo "$duracion $intervalo"
}

# ¿Hay un despliegue en curso? SIN tomar el cerrojo de forma que estorbe: un
# `flock -n -s` (compartido, no bloqueante) que se suelta al instante. El
# despliegue lo toma en exclusiva con `flock -w 600`, así que este sondeo solo
# puede hacerle esperar microsegundos, nunca fallar. Devuelve 0 si hay un
# despliegue en curso o si no se puede saber (falla cerrado: sin certeza, no se
# muestrea); 1 si el cerrojo está libre o nunca ha existido.
despliegue_en_curso() {
    local fichero="${FICHERO_CERROJO_DESPLIEGUE:-/opt/talveg/deploy/.ci-deploy.lock}" fd estado
    [ -e "$fichero" ] || return 1
    exec {fd}<"$fichero" || return 0
    estado=0
    flock -n -s -E 200 "$fd" || estado=$?
    exec {fd}<&-
    [ "$estado" -eq 0 ] && return 1
    return 0
}

# Una línea por muestra, con los contadores acumulados del host que importan
# para saber si hubo presión: PSI `some total` (µs esperando memoria) y las
# muertes por OOM del kernel. RAIZ_PROC solo existe para el test.
linea_contadores_muestreo() {
    local raiz="${RAIZ_PROC:-/proc}" psi="" oom=""
    [ -r "$raiz/pressure/memory" ] && psi="$(sed -n 's/^some .*total=\([0-9]*\).*/\1/p' "$raiz/pressure/memory" || true)"
    [ -r "$raiz/vmstat" ] && oom="$(sed -n 's/^oom_kill \([0-9]*\)$/\1/p' "$raiz/vmstat" || true)"
    echo "psi_some_total_us=${psi:-?} oom_kill=${oom:-?}"
}

# Reloj en segundos. Una función y no `$SECONDS` a pelo para que los tests
# puedan sustituirlo por un reloj que también avance dentro de subshells.
reloj() { echo "$SECONDS"; }

# El cierre del muestreo lleva HECHOS, no un número ambiguo: `muestras` cuenta
# vueltas del bucle (una vuelta con `docker stats` cortado también suma), y lo
# que de verdad se midió es `stats_ok` (vueltas cuyo docker stats devolvió al
# menos una línea con `mem=`). `t_primera` = cuándo cayó la primera muestra
# (un volcado inicial lento se la come); `volcado_inicial|final` = contenedores
# leídos / contenedores que había ("?" si ni se pudo listar). Quien consume
# esa línea (scripts/carga-staging-vigia.sh) decide qué es «completo».
muestreo_memoria() {
    local duracion="$1" intervalo="$2" inicio muestras=0 stats_ok=0 maximo interrumpido=0
    local reserva presupuesto plazo fin_bucle tope espera t0 t_primera="-" salida ini_k ini_n fin_k fin_n hechos
    # Techo de iteraciones, independiente del reloj: aunque `sleep` o el reloj
    # se comportaran de forma rara, nunca hay más muestras que estas.
    maximo=$(( duracion / intervalo + 1 ))
    if despliegue_en_curso; then
        echo "Hay un despliegue en curso (o el cerrojo no se puede leer): no se muestrea." >&2
        return 3
    fi
    echo "=== Muestreo de memoria (REC-196/P33): duración=${duracion}s intervalo=${intervalo}s máx. ${maximo} muestras — solo lectura ==="
    # La duración pedida acota el comando ENTERO, lecturas de cgroup incluidas
    # (docker lento las alargaría): el reloj corre desde antes del primer
    # volcado. El volcado inicial tiene su propio presupuesto corto (que no se
    # coma la línea base) y el final se reserva un tramo mayor (una llamada a
    # docker por contenedor y por dato, ~15 con 7 contenedores).
    inicio="$(reloj)"
    plazo=$(( inicio + duracion ))
    reserva=$(( duracion / 10 )); [ "$reserva" -le 30 ] || reserva=30
    presupuesto=$(( duracion / 10 )); [ "$presupuesto" -le 15 ] || presupuesto=15
    fin_bucle=$(( plazo - reserva ))
    echo "=== Estado inicial de los contenedores ==="
    volcar_cgroup_contenedores 5 $(( inicio + presupuesto ))
    ini_k="$VOLCADO_LEIDOS"; ini_n="$VOLCADO_TOTAL"
    while [ "$muestras" -lt "$maximo" ] && [ "$(reloj)" -lt "$fin_bucle" ]; do
        if despliegue_en_curso; then
            interrumpido=1
            break
        fi
        t0="$(reloj)"
        muestras=$(( muestras + 1 ))
        [ "$t_primera" != "-" ] || t_primera=$(( t0 - inicio ))
        echo "--- muestra ${muestras} $(date -u +%Y-%m-%dT%H:%M:%SZ) t=$(( t0 - inicio ))s ---"
        { free -m | sed -n '2,3p'; } || true
        linea_contadores_muestreo
        # Ni `docker stats` ni la espera rebasan el fin del bucle: el tramo que
        # queda es de la lectura final, y el comando entero no pasa de la duración.
        tope=$(( fin_bucle - $(reloj) )); [ "$tope" -ge 1 ] || tope=1; [ "$tope" -le 15 ] || tope=15
        salida="$(timeout "$tope" docker stats --no-stream --format '{{.Name}} mem={{.MemUsage}} {{.MemPerc}} cpu={{.CPUPerc}}' 2>&1)" || true
        [ -z "$salida" ] || printf '%s\n' "$salida"
        if [[ "$salida" == *" mem="* ]]; then stats_ok=$(( stats_ok + 1 )); fi
        # Cadencia por reloj: lo que tardó la lectura cuenta dentro del intervalo,
        # no se le suma (si no, el muestreo se adelgaza justo cuando el servidor va lento).
        espera=$(( intervalo - ( $(reloj) - t0 ) )); [ "$espera" -ge 0 ] || espera=0
        [ "$espera" -le $(( fin_bucle - $(reloj) )) ] || espera=$(( fin_bucle - $(reloj) ))
        [ "$espera" -ge 0 ] || espera=0
        sleep "$espera"
    done
    echo "=== Estado final de los contenedores (memory.peak = pico de TODA la vida del contenedor) ==="
    volcar_cgroup_contenedores 5 "$plazo"
    fin_k="$VOLCADO_LEIDOS"; fin_n="$VOLCADO_TOTAL"
    hechos="muestras=${muestras} stats_ok=${stats_ok} t_primera=${t_primera}s volcado_inicial=${ini_k}/${ini_n} volcado_final=${fin_k}/${fin_n} duracion=$(( $(reloj) - inicio ))s"
    if [ "$interrumpido" -eq 1 ]; then
        # Sin "Fin del muestreo": el cliente no debe tomar por completa una serie cortada.
        echo "=== Muestreo INTERRUMPIDO tras ${muestras} muestras: empezó un despliegue (${hechos}) ==="
        return 4
    fi
    if [ "$stats_ok" -eq 0 ]; then
        # Ninguna lectura útil de docker stats no es un muestreo: sin «Fin del muestreo».
        echo "=== Muestreo SIN lecturas de docker stats (${hechos}) ==="
        return 5
    fi
    echo "=== Fin del muestreo: ${hechos} ==="
}

# Imagen construida en el runner, no en el VPS (incidente del 2026-09-22, ver la
# cabecera). El cliente de "staging <sha>"/"produccion <sha>" envía por stdin,
# en este orden:
#
#   línea 1: el bundle de Sigstore (cosign sign-blob) del manifiesto, en base64
#            y sin saltos de línea;
#   línea 2: el manifiesto, en base64 y sin saltos de línea;
#   resto:   `docker save caemanager:<sha> | gzip`, hasta el final del stream.
#
# El manifiesto son exactamente dos líneas, `revision=<sha de 40>` y
# `sha256=<hash de 64 del tarball>`. Se firma el manifiesto y no el tarball
# porque `cosign verify-blob` carga el fichero entero en memoria (medido con
# cosign v3.1.3: 347 MB de pico para 300 MB), justo el tipo de presión que
# este cambio quiere quitar del VPS; `sha256sum` lee el tarball por bloques.
#
# La firma es "keyless": el certificado lo emite Fulcio a la identidad OIDC del
# job de GitHub Actions, así que no hay clave de firma que custodiar ni que se
# pueda filtrar junto a la clave SSH. Lo que se exige al certificado está fijado
# aquí, no lo elige el cliente: el workflow deploy.yml de ESTE repositorio en
# refs/heads/main, emitido por GitHub. Quien solo tenga la clave SSH no puede
# producir esa firma.
#
# El commit que se despliega lo ata el MANIFIESTO firmado (`revision=`), no el
# certificado: con `workflow_run`, el SHA del certificado es la punta de main
# cuando arrancó el workflow, que puede ser posterior al commit que pasó su CI
# (run 51681749912, 2026-12-24). Lo que se exige a ese SHA está en
# verificar_firma_imagen.
#
# ESTE repositorio es christophercastrop/Project-Hydra: el código se trasladó
# allí el 2026-11-30 (HydraProyect/Project-Hydra está bloqueado), y el
# 2026-12-04 se decidió volver a desplegar desde él.
# Una firma emitida por el workflow de cualquier otro repositorio, también el de
# HydraProyect, se rechaza. Cambiar estas dos líneas no surte efecto hasta que
# el VPS tenga esta copia del fichero: ver la limitación conocida de la cabecera
# y la sección «REPOSITORIO PERSONAL» de .github/workflows/deploy.yml.
IMAGEN_REPOSITORIO="caemanager"
IDENTIDAD_FIRMA_IMAGEN="https://github.com/christophercastrop/Project-Hydra/.github/workflows/deploy.yml@refs/heads/main"
EMISOR_OIDC_FIRMA_IMAGEN="https://token.actions.githubusercontent.com"
REPOSITORIO_FIRMA_IMAGEN="christophercastrop/Project-Hydra"
MAX_CARACTERES_LINEA_BASE64=65536
MAX_BYTES_IMAGEN=$(( 2 * 1024 * 1024 * 1024 ))

# Lee una línea de stdin de como mucho MAX_CARACTERES_LINEA_BASE64 caracteres
# base64 y la escribe decodificada en $2. `read` y no `head -n1`: sobre una
# tubería, bash lee de uno en uno y no consume nada después del salto de
# línea; `head` leería por bloques y se comería el principio del tarball.
leer_linea_base64() {
    local nombre="$1" destino="$2" linea
    LC_ALL=C IFS= read -r -n "$MAX_CARACTERES_LINEA_BASE64" linea || true
    if [ -z "$linea" ]; then
        echo "::error::no llegó $nombre por stdin — ¿el cliente es un deploy.yml anterior a la imagen construida en CI?" >&2
        return 1
    fi
    if [ "${#linea}" -ge "$MAX_CARACTERES_LINEA_BASE64" ]; then
        echo "::error::$nombre supera ${MAX_CARACTERES_LINEA_BASE64} caracteres — se rechaza." >&2
        return 1
    fi
    if ! [[ "$linea" =~ ^[A-Za-z0-9+/]+=*$ ]]; then
        echo "::error::$nombre no es base64 de una sola línea." >&2
        return 1
    fi
    printf '%s' "$linea" | base64 -d > "$destino" 2>/dev/null || {
        echo "::error::$nombre no se pudo decodificar." >&2
        return 1
    }
}

# Vuelca lo que llega por stdin en $1 (un directorio vacío que ya existe):
# imagen.sigstore.json, imagen.manifiesto e imagen.tar.gz. Solo comprueba la
# forma y el tamaño; la autenticidad es cosa de verificar_firma_imagen.
recibir_imagen_firmada() {
    local dir="$1" bytes
    leer_linea_base64 "el bundle de la firma" "$dir/imagen.sigstore.json" || return 1
    leer_linea_base64 "el manifiesto" "$dir/imagen.manifiesto" || return 1
    head -c "$(( MAX_BYTES_IMAGEN + 1 ))" > "$dir/imagen.tar.gz"
    bytes="$(stat -c %s "$dir/imagen.tar.gz")"
    if [ "$bytes" -eq 0 ]; then
        echo "::error::no llegó la imagen por stdin." >&2
        return 1
    fi
    if [ "$bytes" -gt "$MAX_BYTES_IMAGEN" ]; then
        echo "::error::la imagen supera ${MAX_BYTES_IMAGEN} bytes — se rechaza." >&2
        return 1
    fi
    echo "Imagen recibida: ${bytes} bytes."
}

# Antes de escribir hasta MAX_BYTES_IMAGEN en $1: exige ese espacio libre más
# una reserva, para que recibir la imagen nunca sea lo que llene el disco en el
# que escribe PostgreSQL. ESPACIO_LIBRE_FORZADO solo existe para el test.
RESERVA_BYTES_DISCO=$(( 2 * 1024 * 1024 * 1024 ))
exigir_espacio_para_recibir() {
    local dir="$1" libre
    libre="${ESPACIO_LIBRE_FORZADO:-$(df --output=avail -B1 "$dir" | tail -1 | tr -dc '0-9')}"
    if [ -z "$libre" ] || [ "$libre" -lt $(( MAX_BYTES_IMAGEN + RESERVA_BYTES_DISCO )) ]; then
        echo "::error::no hay espacio en $dir para recibir la imagen (libres: ${libre:-?} bytes; hacen falta $(( MAX_BYTES_IMAGEN + RESERVA_BYTES_DISCO ))) — no se despliega." >&2
        return 1
    fi
}

# Tamaño del tarball de $1 una vez descomprimido, leyendo como mucho
# MAX_BYTES_IMAGEN_EXPANDIDA + 1 bytes: nunca descomprime más de eso, así que un
# gzip que se expanda sin límite no llena nada (solo se cuentan bytes, no se
# escriben). Solo se llama sobre un tarball ya autenticado por
# verificar_firma_imagen. Imprime los bytes, o falla si supera el límite o si el
# gzip está roto.
#
# `head` cierra la tubería al llegar al tope y `gzip` muere por SIGPIPE (o
# sale con error por EPIPE): eso es «demasiado grande», no «gzip roto». Por
# eso el estado de la tubería no se usa: el de gzip se lee de PIPESTATUS y solo
# cuenta cuando el tope NO se alcanzó. `set +o pipefail` es solo defensivo (si
# algún día se activa inherit_errexit, que la tubería no aborte la sustitución).
MAX_BYTES_IMAGEN_EXPANDIDA=$(( 8 * 1024 * 1024 * 1024 ))
medir_bytes_imagen_expandida() {
    local archivo="$1" salida bytes estado_gzip
    salida="$(
        set +o pipefail
        gzip -dc -- "$archivo" 2>/dev/null | head -c "$(( MAX_BYTES_IMAGEN_EXPANDIDA + 1 ))" | wc -c
        echo "${PIPESTATUS[0]}"
    )"
    bytes="$(printf '%s\n' "$salida" | sed -n 1p | tr -dc '0-9')"
    estado_gzip="$(printf '%s\n' "$salida" | sed -n 2p | tr -dc '0-9')"
    if [ -z "$bytes" ]; then
        echo "::error::no se pudo medir el tamaño expandido de la imagen — no se despliega." >&2
        return 1
    fi
    if [ "$bytes" -gt "$MAX_BYTES_IMAGEN_EXPANDIDA" ]; then
        echo "::error::la imagen expandida supera ${MAX_BYTES_IMAGEN_EXPANDIDA} bytes — se rechaza." >&2
        return 1
    fi
    if [ "${estado_gzip:-1}" != "0" ]; then
        echo "::error::el tarball de la imagen no es un gzip válido — no se despliega." >&2
        return 1
    fi
    printf '%s\n' "$bytes"
}

# Antes de `docker load` del tarball en $1 (ya verificado): exige libre, en el
# directorio raíz de Docker, dos veces el tamaño expandido —las capas se
# materializan sin comprimir en el content store y otra vez en el overlay— más
# la misma reserva que al recibir. La recepción solo reservó el tamaño
# COMPRIMIDO; sin esto una imagen válida podía llenar el disco de PostgreSQL al
# cargarse (2026-08-26, 2026-08-29, 2026-09-13). Si no se puede medir, falla
# cerrado. Va DESPUÉS de verificar_firma_imagen: descomprimir datos sin
# autenticar abriría una bomba gzip. ESPACIO_LIBRE_DOCKER_FORZADO solo existe
# para el test.
exigir_espacio_para_cargar() {
    local dir="$1" expandido raiz libre necesario
    expandido="$(medir_bytes_imagen_expandida "$dir/imagen.tar.gz")" || return 1
    raiz="$(docker info --format '{{.DockerRootDir}}' 2>/dev/null)" || raiz=""
    if [ -z "$raiz" ]; then
        echo "::error::no se pudo leer el directorio raíz de Docker para medir el espacio — no se despliega." >&2
        return 1
    fi
    libre="${ESPACIO_LIBRE_DOCKER_FORZADO:-$(df --output=avail -B1 "$raiz" 2>/dev/null | tail -1 | tr -dc '0-9' || true)}"
    necesario=$(( 2 * expandido + RESERVA_BYTES_DISCO ))
    if [ -z "$libre" ] || [ "$libre" -lt "$necesario" ]; then
        echo "::error::no hay espacio en $raiz para cargar la imagen (expandida: $expandido bytes; libres: ${libre:-?}; hacen falta $necesario) — no se despliega." >&2
        return 1
    fi
    echo "Espacio para cargar la imagen: $libre bytes libres en $raiz, hacen falta $necesario."
}

# Imprime el commit de main sobre el que corrió el workflow que firmó: el que
# declara el certificado del bundle $1. Se lee sin validar nada, y no hace falta:
# verificar_firma_imagen se lo pasa a cosign como valor exigido, y cosign lo
# compara con el certificado que sí valida. El DER guarda ese SHA como texto (en
# las extensiones de Fulcio 1.3, 1.10, 1.13 y 1.19), así que basta buscarlo, sin
# depender de openssl. Falla si no hay ninguno o si hay más de uno distinto.
commit_del_firmante() {
    local bundle="$1" certificado commits
    certificado="$(tr -d '\r\n' < "$bundle" \
        | sed -nE 's/.*"certificate"[[:space:]]*:[[:space:]]*\{[[:space:]]*"rawBytes"[[:space:]]*:[[:space:]]*"([A-Za-z0-9+/=]+)".*/\1/p')" || return 1
    commits="$(printf '%s' "$certificado" | base64 -d 2>/dev/null | LC_ALL=C grep -aoE '[0-9a-f]{40}' | sort -u)" || return 1
    [[ "$commits" =~ ^[0-9a-f]{40}$ ]] || return 1
    printf '%s\n' "$commits"
}

# El workflow que firmó corrió sobre $3, posterior al commit $2 que se despliega:
# solo vale si $2 ya estaba en main cuando se firmó y $3 sigue en main. Falla
# cerrado si git no puede comprobarlo. La referencia va completa: `main` a secas
# elegiría antes una etiqueta con ese nombre que la rama.
exigir_firmante_posterior_en_main() {
    local repo="$1" sha="$2" firmante="$3"
    if ! git -C "$repo" fetch --quiet --no-tags origin +refs/heads/main:refs/remotes/origin/main < /dev/null; then
        echo "::error::git fetch de main falló: no se puede comprobar el commit $firmante del workflow que firmó — no se despliega." >&2
        return 1
    fi
    if ! git -C "$repo" merge-base --is-ancestor "$firmante" refs/remotes/origin/main < /dev/null; then
        echo "::error::el workflow que firmó corrió sobre $firmante, que no está en main — no se despliega." >&2
        return 1
    fi
    if ! git -C "$repo" merge-base --is-ancestor "$sha" "$firmante" < /dev/null; then
        echo "::error::el workflow que firmó corrió sobre $firmante, que no contiene $sha — no se despliega." >&2
        return 1
    fi
}

# Verifica, en este orden y sin atajos: la firma del manifiesto contra la
# identidad fijada arriba; que el workflow corriera sobre el SHA pedido o, solo
# si lo disparó el fin de un CI (`workflow_run`), sobre un commit posterior de
# main; que el manifiesto sea exactamente las dos líneas esperadas y nombre ese
# SHA; y que el tarball recibido tenga el hash que el manifiesto firmado
# declara. Falla cerrado: sin cosign no hay despliegue. COSIGN solo existe para
# que el test apunte a un cosign falso.
# Argumentos: directorio con lo recibido, SHA que se despliega y un repositorio
# git cuyo `origin` es este repositorio (solo se usa si los commits difieren).
verificar_firma_imagen() {
    local dir="$1" sha="$2" repo="${3:-}" cosign="${COSIGN:-/usr/local/bin/cosign}"
    local re_manifiesto='^revision=([0-9a-f]{40})'$'\n''sha256=([0-9a-f]{64})$'
    local manifiesto revision hash_firmado hash_recibido firmante exigencias=()
    if ! [[ "$sha" =~ ^[0-9a-f]{40}$ ]]; then
        echo "::error::SHA no válido para verificar la imagen: '$sha'" >&2
        return 1
    fi
    if [ -z "$repo" ]; then
        echo "::error::falta el repositorio con el que comprobar quién firmó la imagen — no se despliega." >&2
        return 1
    fi
    if [ ! -x "$cosign" ]; then
        echo "::error::cosign no está instalado en $cosign: sin él no se puede verificar la firma de la imagen y no se despliega." >&2
        return 1
    fi
    if ! firmante="$(commit_del_firmante "$dir/imagen.sigstore.json")"; then
        echo "::error::el certificado de la firma no declara un único commit — no se despliega." >&2
        return 1
    fi
    exigencias=(--certificate-github-workflow-sha "$firmante")
    # La vía manual firma siempre sobre el commit que despliega: si difieren,
    # solo puede ser el disparo automático al terminar un CI.
    [ "$firmante" = "$sha" ] || exigencias+=(--certificate-github-workflow-trigger workflow_run)
    if ! "$cosign" verify-blob \
            --bundle "$dir/imagen.sigstore.json" \
            --certificate-identity "$IDENTIDAD_FIRMA_IMAGEN" \
            --certificate-oidc-issuer "$EMISOR_OIDC_FIRMA_IMAGEN" \
            --certificate-github-workflow-repository "$REPOSITORIO_FIRMA_IMAGEN" \
            --certificate-github-workflow-ref refs/heads/main \
            "${exigencias[@]}" \
            "$dir/imagen.manifiesto"; then
        echo "::error::la firma de la imagen NO es válida para $sha (identidad exigida: $IDENTIDAD_FIRMA_IMAGEN) — no se despliega." >&2
        return 1
    fi
    if [ "$firmante" != "$sha" ]; then
        exigir_firmante_posterior_en_main "$repo" "$sha" "$firmante" || return 1
    fi
    manifiesto="$(cat "$dir/imagen.manifiesto")"
    if ! [[ "$manifiesto" =~ $re_manifiesto ]]; then
        echo "::error::el manifiesto firmado no tiene la forma esperada (revision=…, sha256=…) — no se despliega." >&2
        return 1
    fi
    revision="${BASH_REMATCH[1]}"
    hash_firmado="${BASH_REMATCH[2]}"
    if [ "$revision" != "$sha" ]; then
        echo "::error::el manifiesto firmado es de $revision, no de $sha — no se despliega." >&2
        return 1
    fi
    hash_recibido="$(sha256sum "$dir/imagen.tar.gz" | cut -d' ' -f1)"
    if [ "$hash_recibido" != "$hash_firmado" ]; then
        echo "::error::el tarball recibido no coincide con el hash firmado — no se despliega." >&2
        return 1
    fi
    echo "Firma de la imagen verificada: $sha, sha256 $hash_firmado, firmada por el workflow en $firmante."
}

# Carga en Docker el tarball YA verificado y comprueba que trae la etiqueta que
# se va a arrancar, con la revisión que declara su etiqueta OCI.
cargar_imagen_verificada() {
    local dir="$1" sha="$2" revision
    docker load -i "$dir/imagen.tar.gz" || return 1
    revision="$(docker image inspect "${IMAGEN_REPOSITORIO}:${sha}" --format '{{index .Config.Labels "org.opencontainers.image.revision"}}')" || {
        echo "::error::el tarball no contiene ${IMAGEN_REPOSITORIO}:${sha}." >&2
        return 1
    }
    if [ "$revision" != "$sha" ]; then
        echo "::error::${IMAGEN_REPOSITORIO}:${sha} declara la revisión '$revision'." >&2
        return 1
    fi
}

# Comprobación de SOLO LECTURA de las dos claves de Stripe en el `.env` del
# entorno (P18b, decisiones del 2026-09-19): responde «¿existe y tiene la forma
# esperada?» SIN imprimir el valor — ni entero, ni un trozo, ni su longitud. Lo
# único que sale de aquí es una categoría (ausente / modo producción / modo
# prueba / forma inesperada), que llega al log de GitHub Actions del paso SSH.
#
# Por qué vive aquí y no en un comando SSH propio: la clave SSH del pipeline es
# de comando forzado (`staging`, `produccion <sha>`, `secretos`), no un acceso de
# solo lectura, y ampliar ese comando exigiría editar /root/.ssh/authorized_keys,
# cosa que esta clave no puede hacer por sí misma. Igual que
# volcar_diagnostico_memoria, corre DENTRO del comando ya permitido, tras un
# despliegue sano: no abre ningún acceso nuevo, no escribe nada y nunca hace
# fallar un despliegue (siempre devuelve 0). La contrapartida: solo se ejecuta al
# desplegar, no a demanda; y un cambio a ESTE fichero tarda un despliegue en
# surtir efecto (ver la cabecera).
#
# Argumentos: fichero `.env` del entorno; etiqueta del entorno ("produccion" o
# "staging"). En producción se espera una clave de modo producción; en staging,
# de prueba — una clave live en staging se avisa como `::warning::`.
verificar_secretos_de_stripe() {
    local fichero_env="$1" entorno="$2"

    if [ ! -r "$fichero_env" ]; then
        echo "=== Stripe ($entorno): no se pudo leer $(basename "$fichero_env") — sin comprobar ===" >&2
        return 0
    fi

    echo "=== Stripe ($entorno): presencia y forma de las claves en $(basename "$fichero_env") (valores NO impresos) ==="
    local clave valor categoria
    for clave in Stripe__ApiKey Stripe__WebhookSecret; do
        # Gana la ÚLTIMA aparición, como en el formato dotenv de Compose. El valor
        # vive solo en esta variable local; nunca se pasa a echo/printf.
        valor="$(awk -v k="$clave" 'index($0, k "=") == 1 { v = $0; sub(/^[^=]*=/, "", v); ultimo = v; visto = 1 } END { if (visto) print ultimo }' "$fichero_env")"
        valor="${valor%$'\r'}"
        case "$valor" in
            \'*\') valor="${valor#\'}"; valor="${valor%\'}" ;;
            \"*\") valor="${valor#\"}"; valor="${valor%\"}" ;;
        esac

        categoria="forma inesperada"
        if [ -z "$valor" ]; then
            categoria="ausente"
        else
            case "$clave:$valor" in
                Stripe__ApiKey:sk_live_?*|Stripe__ApiKey:rk_live_?*) categoria="modo producción" ;;
                Stripe__ApiKey:sk_test_?*|Stripe__ApiKey:rk_test_?*) categoria="modo prueba" ;;
                Stripe__WebhookSecret:whsec_?*) categoria="presente (whsec_…)" ;;
            esac
        fi
        valor=""

        echo "  $clave: $categoria"
        case "$entorno:$clave:$categoria" in
            *:*:"forma inesperada")
                echo "::warning::$clave en el .env de $entorno tiene una forma inesperada (¿pegada en la variable equivocada?)."
                ;;
            produccion:Stripe__ApiKey:"modo prueba")
                echo "::warning::Stripe__ApiKey de PRODUCCIÓN es una clave de modo prueba: no cobrará ni leerá suscripciones reales."
                ;;
            staging:Stripe__ApiKey:"modo producción")
                echo "::warning::Stripe__ApiKey de STAGING es una clave de MODO PRODUCCIÓN: staging solo debe llevar claves de prueba."
                ;;
        esac
    done
    return 0
}

# Guion que guarda los logs de los contenedores en un fichero del VPS.
VOLCADO_LOGS_GUION="${VOLCADO_LOGS_GUION:-/opt/talveg/deploy/volcado-logs.sh}"
# Techo de cada llamada a Docker del diagnóstico: quien llama tiene el cerrojo.
TECHO_DIAGNOSTICO_S="${TECHO_DIAGNOSTICO_S:-30}"

# Relevo fallido (la versión nueva no quedó sirviendo). Todo lo que este guion
# escribe llega al log del run de deploy.yml, que es PÚBLICO: aquí solo sale una
# línea de estado por contenedor (nombre, estado, salud, código de salida y
# reinicios, leídos con `docker inspect --format`; sin variables de entorno,
# imagen ni orden de arranque) y la ruta del volcado de sus logs, que
# deploy/volcado-logs.sh deja en un fichero 0600 del VPS. Nunca `docker logs`
# directo aquí: la app, la base de datos y Caddy registran datos de
# Trabajadores de cualquier Tenant propietario y URIs con tokens de un solo uso
# (decisión del 2026-12-06, condición c de la cabecera de deploy.yml).
#
# El stderr de `docker compose` va a /dev/null: Compose carga el .env al leer
# el proyecto y, si no lo puede interpretar (una comilla sin cerrar), cita el
# valor en su error. `ps -a -q` (solo ids) existe en todas las versiones de
# Compose v2, a diferencia de algunas plantillas de `ps --format`; `-a`: un
# contenedor que salió (el migrador, una ranura parada) también es diagnóstico.
# Siempre devuelve 0; quien llama sale con 1 a continuación.
# Argumentos: etiqueta del volcado, contenedores que no son del proyecto y
# también se vuelcan (el Caddy compartido, en staging; separados por espacios)
# y los argumentos de `docker compose`.
informar_relevo_fallido() {
    local etiqueta="$1" extra="$2" ids id linea nombre nombres="" listado_incompleto=0
    shift 2
    echo "=== Relevo fallido — estado de los contenedores ===" >&2
    if ! ids="$(timeout -k 10 "$TECHO_DIAGNOSTICO_S" docker compose "$@" ps -a -q 2>/dev/null)"; then
        echo "(docker compose ps falló o superó ${TECHO_DIAGNOSTICO_S} s; su error no se imprime porque puede citar el .env)" >&2
        ids=""
        listado_incompleto=1
    fi
    # Sin comillas a propósito: un id o nombre por palabra, ninguno con espacios.
    # Un contenedor que no se puede inspeccionar se vuelca igual, por su id.
    # shellcheck disable=SC2086
    for id in $ids $extra; do
        if linea="$(timeout -k 10 "$TECHO_DIAGNOSTICO_S" docker inspect --format '{{.Name}} estado={{.State.Status}} salud={{if .State.Health}}{{.State.Health.Status}}{{else}}-{{end}} salida={{.State.ExitCode}} reinicios={{.RestartCount}}' "$id" 2>/dev/null)"; then
            linea="${linea#/}"
            echo "  $linea" >&2
            nombre="${linea%% *}"
        else
            echo "  ${id}: no se pudo inspeccionar" >&2
            nombre="${id//[^A-Za-z0-9_.-]/}"
        fi
        [ -n "$nombre" ] || continue
        case " $nombres " in *" $nombre "*) ;; *) nombres="$nombres $nombre" ;; esac
    done
    # shellcheck disable=SC2086
    VOLCADO_LISTADO_INCOMPLETO="$listado_incompleto" bash "$VOLCADO_LOGS_GUION" "$etiqueta" $nombres < /dev/null >&2 \
        || echo "No se pudo ejecutar $VOLCADO_LOGS_GUION: los logs de los contenedores no se han guardado, y tampoco se imprimen aquí." >&2
    return 0
}

# Un despliegue no devuelve un entorno a un commit anterior al último que llegó a
# sano en él.
#
# Desde el 2026-12-24 deploy.yml despliega un commit que pasó su CI aunque main
# haya avanzado, así que dos runs pueden llegar aquí en desorden (uno esperó
# más ejecutor que otro, o una aprobación de producción se dio tarde). Se
# comprueba bajo el cerrojo y contra el historial que escribe
# imagenes-retenidas.sh, el último despliegue que llegó a sano: solo pasa el
# mismo commit o un descendiente suyo. Un relevo que conmuta y sale con 1, o un
# `registrar` fallido, no quedan en el historial. Volver atrás a propósito es
# volver-atras.sh. El mensaje empieza por «run obsoleto para despliegue» porque
# scripts/esperar-ci.sh distingue así un descarte de un despliegue fallido.
#
# Cierra en fallo: si hay historial y no se puede leer, o git no puede comparar
# los dos commits, no se despliega. Sin historial (entorno nuevo) solo avisa.
exigir_no_retroceder() {
    local repo="$1" entorno="$2" sha="$3" ultimo estado=0
    if [ ! -e "${DIR_HISTORIAL_DESPLIEGUES:-/var/lib/talveg/despliegues}/$entorno" ]; then
        echo "::warning::$entorno no tiene historial de despliegues: no se puede comprobar que $sha sea posterior al desplegado." >&2
        return 0
    fi
    if ! ultimo="$(bash "$repo/deploy/imagenes-retenidas.sh" ultimo "$entorno" < /dev/null)"; then
        echo "::error::no se pudo leer el último despliegue de $entorno: no se despliega $sha sin saber si retrocede." >&2
        return 1
    fi
    [ "$sha" != "$ultimo" ] || return 0
    if ! git -C "$repo" fetch --quiet --no-tags origin +refs/heads/main:refs/remotes/origin/main < /dev/null; then
        echo "::error::git fetch de main falló: no se puede comparar $sha con $ultimo." >&2
        return 1
    fi
    git -C "$repo" merge-base --is-ancestor "$ultimo" "$sha" < /dev/null || estado=$?
    case "$estado" in
        0) return 0 ;;
        1) echo "::error::run obsoleto para despliegue — $sha no es posterior a $ultimo, el último desplegado en $entorno: no se despliega hacia atrás. Para volver a una versión anterior, deploy/volver-atras.sh." >&2 ;;
        *) echo "::error::git no pudo comparar $sha con $ultimo (código $estado): no se despliega." >&2 ;;
    esac
    return 1
}

main() {
exigir_modo_permitido_para_clave "$@" || exit 1

read -r ENTORNO SHA <<< "${SSH_ORIGINAL_COMMAND:-}"

# "muestreo-memoria" es de solo lectura y NO toma el cerrojo de despliegue:
# se atiende aquí, antes del `case`, del cerrojo, del checkout y de cualquier
# cosa que toque el estado (ver muestreo_memoria más arriba). La validación
# es sobre la orden entera, no sobre el primer token.
if [ "$ENTORNO" = "muestreo-memoria" ]; then
    PARAMETROS_MUESTREO="$(validar_orden_muestreo "${SSH_ORIGINAL_COMMAND:-}")" || {
        echo "Orden de muestreo no válida: se espera 'muestreo-memoria <${MUESTREO_DURACION_MIN}-${MUESTREO_DURACION_MAX} s> <${MUESTREO_INTERVALO_MIN}-${MUESTREO_INTERVALO_MAX} s>' y nada más." >&2
        exit 1
    }
    read -r DURACION_MUESTREO INTERVALO_MUESTREO <<< "$PARAMETROS_MUESTREO"
    muestreo_memoria "$DURACION_MUESTREO" "$INTERVALO_MUESTREO" || exit $?
    exit 0
fi

case "$ENTORNO" in
  staging|produccion|secretos) ;;
  *)
    echo "Entorno no permitido: '${ENTORNO:-<vacio>}'" >&2
    exit 1
    ;;
esac

# Cerrojo exclusivo de TODO el despliegue (REC-199, revisión adversarial del
# handoff HO-199-01) — no solo del build. staging y producción son DOS
# proyectos Compose sobre el MISMO checkout /opt/talveg (`context: ../..` en
# ambos docker-compose.*.yml) y el MISMO daemon Docker. El `needs: staging`
# de .github/workflows/deploy.yml solo serializa staging y producción DENTRO
# de un mismo run — no protege contra un run B (staging de un push más
# reciente) corriendo a la vez que el `produccion` de un run A cuya
# aprobación manual tardó horas en llegar (el propio script ya asume esa
# demora, ver el comentario de más abajo sobre el SHA). Sin cerrojo, dos
# `resolve-deploy-sha.sh` concurrentes se pisan el `git checkout --detach`
# del mismo /opt/talveg (mezcla de dos commits a medias, sin relación con la
# memoria) y dos `docker load` + `up` concurrentes se reemplazarían
# contenedores a medias el uno al otro. Un
# timeout de 10 min falla con un mensaje claro en vez de colgar el job de
# GitHub Actions indefinidamente si el despliegue que tiene el cerrojo
# nunca lo suelta.
exec 9>/opt/talveg/deploy/.ci-deploy.lock
if ! flock -w 600 9; then
  echo "No se pudo obtener el cerrojo de despliegue en 10 min — otro despliegue (staging o producción) sigue en marcha sobre /opt/talveg." >&2
  exit 1
fi

# "secretos" (REC-014/P37) no construye ni despliega nada — solo actualiza
# .env bajo el mismo cerrojo (para no pisarse con un build que lo esté
# leyendo en ese instante) y termina. Corta aquí, antes de tocar el checkout
# git o el disco, que son cosa de "staging"/"produccion".
if [ "$ENTORNO" = "secretos" ]; then
    actualizar_secretos_produccion
    exit 0
fi

# Orden deliberado (revisión adversarial del 2026-09-23): NADA toca el
# checkout de /opt/talveg hasta que la firma de la imagen está verificada.
# resolve-deploy-sha.sh hace `git checkout --detach`, y ese checkout incluye
# ESTE fichero, que es el comando forzado: si el checkout fuera antes que la
# firma, quien tuviera solo la clave SSH podría pedir un commit antiguo de main
# con una firma basura, fallar la verificación y dejar en disco el
# ci-deploy.sh anterior a este cambio — que en la siguiente llamada volvería
# a compilar en el VPS. Un commit anterior a este cambio no tiene firma del
# workflow (el job `imagen` no existía), así que verificar primero lo cierra.
if ! [[ "${SHA:-}" =~ ^[0-9a-f]{40}$ ]]; then
    echo "SHA inválido: '${SHA:-}' — se esperaba un hash completo de 40 caracteres hexadecimales" >&2
    exit 1
fi

# Antes de recibir cientos de MB y sin tocar el checkout: solo lee.
exigir_no_retroceder /opt/talveg "$ENTORNO" "$SHA" || exit 1

# Mantener el disco por debajo del umbral ANTES de recibir la imagen (hasta
# MAX_BYTES_IMAGEN en /var/tmp) y antes de `docker load`. Un disco lleno deja
# a PostgreSQL sin poder escribir, lo que tumba produccion aunque nadie haya
# desplegado nada. Paso el 2026-08-26 y otra vez el 2026-08-29, con 23 GB de
# cache de build sin usar acumulada porque este guion no la retiraba nunca.
# Tiene que ir antes de `docker load`: liberar-disco.sh hace `docker image
# prune -af`, que borraría la imagen recién cargada mientras ningún contenedor
# la use todavía. `< /dev/null`: stdin es la imagen y nadie más debe leerlo.
#
# Si tras liberar el disco sigue critico, liberar-disco.sh corta aqui: mejor
# un despliegue que no arranca con un mensaje claro que uno que se rompe a
# medias y se lleva la base de datos por delante.
#
# Antes, la retención de P1-F1: liberar-disco.sh ya no poda las caemanager:<sha>
# etiquetadas, y las de despliegues que fallaron tras cargarse nunca llegan al
# `retener` que sigue a un despliegue sano. Conserva el historial y lo que usa
# un contenedor; sin historial legible no retira ninguna; nunca hace fallar el
# despliegue.
bash /opt/talveg/deploy/imagenes-retenidas.sh retener < /dev/null \
    || echo "::warning::la retención de imágenes previa falló: revisa 'docker image ls caemanager'."
bash /opt/talveg/deploy/liberar-disco.sh < /dev/null
exigir_espacio_para_recibir /var/tmp || exit 1

# Recibir (vaciar stdin en un directorio temporal) y verificar la firma, en
# este orden y antes del checkout (ver arriba).
DIR_IMAGEN="$(mktemp -d /var/tmp/ci-deploy-imagen.XXXXXX)"
trap 'rm -rf "$DIR_IMAGEN"' EXIT
recibir_imagen_firmada "$DIR_IMAGEN" || exit 1
verificar_firma_imagen "$DIR_IMAGEN" "$SHA" /opt/talveg || exit 1
# Recibir solo reservó el tamaño comprimido; `docker load` materializa las
# capas sin comprimir. Ya autenticada, se mide expandida y se exige espacio.
exigir_espacio_para_cargar "$DIR_IMAGEN" || exit 1

bash /opt/talveg/deploy/resolve-deploy-sha.sh /opt/talveg "$SHA" < /dev/null

cd /opt/talveg/deploy/local

# Ya no hay build en el VPS, ni por tanto LIMITE_MEMORIA_BUILD (REC-199): el
# techo de 2560m que acotaba el `dotnet publish` dejó de caber en la memoria
# disponible (MemAvailable entre 2109 y 2204 MB medido el 2026-09-22) y csc
# moría por OOM en cada despliegue. La imagen llega construida y firmada desde
# el runner (ver recibir_imagen_firmada) y aquí solo se carga.

# Capturar logs y estado de los contenedores si el despliegue no llega a sano —
# auditoria de colas, 2026-08-30: un fallo de "is unhealthy" solo dejaba esa
# frase en el log de CI, sin la excepcion real que la causo. El job de
# despliegue no tiene forma de leerlos despues (el contenedor puede haberse
# reiniciado o el proceso ya no existir), asi que hay que capturarlos AQUI,
# en el momento del fallo. Desde el 2026-12-06 los logs NO salen por el canal
# que llega al log de GitHub Actions (público): van a un fichero 0600 del VPS
# y el run solo recibe el estado de los contenedores y la ruta. Ver
# informar_relevo_fallido y deploy/volcado-logs.sh.
volcar_diagnostico_si_falla() {
    local fichero_compose="$1" env_file="${2:-}"
    local args=(-f "$fichero_compose")
    [ -n "$env_file" ] && args+=(--env-file "$env_file")

    # Antes de tocar nada: los contenedores actuales aún son los que llevan
    # horas de tráfico real (ver volcar_pico_memoria_previo).
    volcar_pico_memoria_previo

    # La imagen ya pasó verificar_firma_imagen. `app` y `migrador` usan la
    # misma (`image: caemanager:${IMAGEN_TAG}` en docker-compose.*.yml), y
    # `--no-build` impide que Compose vuelva a compilar en el VPS si por lo
    # que sea la etiqueta no estuviera: en ese caso falla, no construye.
    if ! cargar_imagen_verificada "$DIR_IMAGEN" "$SHA"; then
        echo "=== La imagen verificada no se pudo cargar — el stack actual sigue sirviendo ===" >&2
        exit 1
    fi
    volcar_contadores_memoria_host "tras cargar la imagen"
    export IMAGEN_TAG="$SHA"

    # P1-F2: relevo sin corte en vez de recrear el contenedor de la app. La
    # versión nueva arranca en la ranura libre (app-azul/app-verde) junto a la
    # que sirve, con el mismo `up -d --wait --no-build` de siempre para los
    # demás servicios; cuando está sana, Caddy conmuta y la anterior drena sus
    # circuitos. Si no llega a sana, la anterior sigue sirviendo y se sale con 1
    # como antes. También se sale con 1 con la nueva ya conmutada si queda viva
    # una imagen que ignora la guarda de correo: lo dice su ::error::. Ver la
    # cabecera de deploy/relevo-app.sh.
    if ! bash /opt/talveg/deploy/relevo-app.sh desplegar "$ENTORNO" "$SHA" < /dev/null; then
        informar_relevo_fallido "${ENTORNO}-${SHA:0:7}" "$([ "$ENTORNO" = staging ] && echo caemanager-caddy)" "${args[@]}"
        exit 1
    fi

    volcar_diagnostico_memoria

    # P1-F1: el despliegue llegó a sano, así que entra en el historial del
    # entorno (del que sale el «anterior» de deploy/volver-atras.sh) y se
    # retiran las imágenes caemanager:<sha> que exceden las N retenidas.
    # `retener` recibe el entorno y el SHA para comprobar que el registro llegó
    # al historial: si no llegó (o el historial no se puede leer), no retira
    # ninguna imagen, solo avisa.
    # `|| echo`: ninguno de los dos convierte en fallo un despliegue sano.
    bash /opt/talveg/deploy/imagenes-retenidas.sh registrar "$ENTORNO" "$SHA" < /dev/null \
        || echo "::warning::no se pudo registrar $SHA en el historial de $ENTORNO: «volver-atras.sh $ENTORNO anterior» no lo verá y la retención no retirará ninguna imagen."
    bash /opt/talveg/deploy/imagenes-retenidas.sh retener "$ENTORNO" "$SHA" < /dev/null \
        || echo "::warning::la retención de imágenes falló: revisa 'docker image ls caemanager'."

    # Solo lectura y sin imprimir valores (P18b). `|| true`: una comprobación de
    # diagnóstico nunca debe convertir en fallo un despliegue que ya llegó a sano
    # (set -e está activo en este fichero).
    case "$fichero_compose" in
        *staging*) verificar_secretos_de_stripe "${env_file:-.env}" staging || true ;;
        *) verificar_secretos_de_stripe "${env_file:-.env}" produccion || true ;;
    esac
}

case "$ENTORNO" in
  staging)
# --wait (el `up` lo hace ahora deploy/relevo-app.sh, con el mismo --wait y
# --wait-timeout 180): `up -d` a secas devuelve en cuanto los contenedores ARRANCAN, no
# cuando estan sanos. El 2026-08-29 el despliegue de 669e3108 reporto
# "success" en staging y produccion mientras la aplicacion de staging estaba
# en `Restarting (139)` en bucle: el CD dio por bueno un despliegue roto y el
# fallo se descubrio horas despues, por otra via. Con --wait, compose espera a
# que los servicios con healthcheck (app y db) esten healthy y el resto
# running, y falla si no llegan.
#
# 180 s con holgura: el arranque de la aplicacion incluye aplicar migraciones
# pendientes, que tras varias semanas pueden ser muchas.
    volcar_diagnostico_si_falla docker-compose.staging.yml .env.staging
    ;;
  produccion)
    volcar_diagnostico_si_falla docker-compose.produccion.yml
    ;;
esac

}

# Guarda de "source" (hallazgo de Codex sobre la primera versión de este
# incremento): deploy/ci-deploy-secretos.tests.sh hace `source` de ESTE
# fichero para probar CLAVES_PERMITIDAS_SECRETOS_PRODUCCION y
# actualizar_secretos_produccion tal cual corren de verdad contra el VPS, en
# vez de mantener una copia aparte que podía desincronizarse en silencio.
# `${BASH_SOURCE[0]} = $0` solo es cierto cuando el fichero se EJECUTA
# directamente (como lo invoca el comando forzado de SSH); al hacerle
# `source`, `$0` es el del script que lo importa y `main` no se dispara solo.
if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    main "$@"
fi
