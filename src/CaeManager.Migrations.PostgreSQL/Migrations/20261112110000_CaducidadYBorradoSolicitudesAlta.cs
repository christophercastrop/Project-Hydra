using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>
/// Caducidad y borrado de datos personales de las Solicitudes de alta (A8, DA-7). <c>SolicitudesAlta</c> sigue
/// cerrada (RLS con FORCE, sin políticas, sin privilegios para los roles de la aplicación); el trabajo programado
/// llega a ella por dos funciones <c>SECURITY DEFINER</c> acotadas, una por operación, que ejecuta solo
/// <c>cae_app_runtime</c> y que devuelven únicamente un recuento:
/// <list type="bullet">
/// <item><c>app_alta_caducar_solicitudes</c> pasa a <c>Caducada</c> las Solicitudes de alta de <c>Iniciada</c>,
/// <c>CorreoVerificado</c>, <c>DatosCompletos</c> y <c>PendientePago</c> cuyo plazo (<c>CaducaEnUtc</c>, 7 días desde
/// <c>CreadaEnUtc</c>) ya venció según el reloj de la base y que además llevan creadas al menos 168 horas
/// (un <c>CaducaEnUtc</c> adelantado no basta). Los plazos de las dos funciones son horas exactas y las dos fijan
/// <c>TimeZone</c> a UTC, para que un cambio de hora de la zona de la conexión no los desplace. Espejo de <c>SolicitudAlta.Caducar</c>: nada que esté en
/// <c>Pagada</c>, <c>Completada</c>, <c>Reembolsada</c>, <c>DerivadaAAcceso</c> ni <c>Bloqueada</c>. Una Solicitud de
/// alta en <c>PendientePago</c> espera además 4 días desde que entró en ese estado: <c>MarcarPagada</c> solo parte de
/// <c>PendientePago</c> y el dominio fija que lo pagado está pagado aunque el plazo haya vencido, así que caducar una
/// fila con una sesión de Checkout aún pagable, o con el aviso de un pago ya hecho todavía por llegar (Stripe
/// reintenta la entrega hasta 3 días y la sesión dura como mucho 24 h), dejaría un cobro sin Tenant. Es un margen
/// de seguridad, no una regla de producto: el criterio definitivo (reconciliar con Stripe antes de caducar) es
/// decisión pendiente del incremento del webhook de pago.</item>
/// <item><c>app_alta_borrar_datos_personales</c> borra los datos personales de las <c>Caducada</c> con 30 días
/// desde <c>CreadaEnUtc</c>: los mismos campos que <c>SolicitudAlta.BorrarDatosPersonales</c>, las filas de
/// <c>AceptacionesSolicitudAlta</c> y marca <c>DatosPersonalesBorradosEnUtc</c>. Repetirla no cambia nada, y deja
/// una fila en <c>TrazasPurga</c> con el recuento, como las demás purgas.</item>
/// </list>
/// Las dos trabajan por lotes (<c>p_lote</c> entre 1 y 1000) con <c>FOR UPDATE SKIP LOCKED</c>: dos instancias del
/// trabajo, o una transacción que ya retiene la fila (la verificación del correo), no se esperan ni se pisan. Frente
/// al webhook de pago, que actualiza de forma optimista, la protección es que cada fila que cambian incrementa
/// <c>VersionFila</c> (un escritor que leyó antes falla en vez de sobrescribir) y el margen de <c>PendientePago</c>.
/// Los plazos y el estado de origen están escritos dentro: el rol de la aplicación puede pedir el trabajo, pero no
/// adelantarlo ni elegir una fila. Como el resto de purgas no exigen el contexto firmado, porque no hay petición de
/// usuario detrás: las dispara el servicio de fondo de la plataforma.
/// </summary>
public partial class CaducidadYBorradoSolicitudesAlta : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $ampliacion$
            DECLARE
                v_nombre name;
            BEGIN
                FOR v_nombre IN
                    SELECT c.conname FROM pg_catalog.pg_constraint c
                     WHERE c.conrelid = 'public."TrazasPurga"'::regclass AND c.contype = 'c'
                       AND pg_catalog.pg_get_constraintdef(c.oid) LIKE '%IniciosSesion%'
                LOOP
                    EXECUTE pg_catalog.format('ALTER TABLE public."TrazasPurga" DROP CONSTRAINT %I', v_nombre);
                END LOOP;
            END
            $ampliacion$;
            ALTER TABLE public."TrazasPurga" ADD CONSTRAINT "CK_TrazasPurga_Purga"
                CHECK ("Purga" IN ('IniciosSesion', 'SesionesUsuario', 'RegistrosAuditoria', 'SolicitudesAlta'));

            CREATE FUNCTION public.app_alta_caducar_solicitudes(p_lote integer) RETURNS integer
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                SET TimeZone TO 'UTC'
                AS $$
            DECLARE
                v_ahora timestamp with time zone;
                v_filas integer;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: no vería ninguna Solicitud de alta', current_user;
                END IF;
                IF p_lote IS NULL OR p_lote < 1 OR p_lote > 1000 THEN
                    RAISE EXCEPTION 'El tamaño del lote tiene que estar entre 1 y 1000' USING ERRCODE = '22023';
                END IF;

                v_ahora := pg_catalog.clock_timestamp();

                -- SKIP LOCKED: una fila que otra transacción tiene bloqueada (otra instancia, la verificación del
                -- correo) se deja para la siguiente pasada en vez de esperarla. Los plazos se comparan con el reloj
                -- de la base. PendientePago espera 96 horas desde que entró: ver el comentario de la migración.
                -- Los plazos son horas exactas, no días naturales (con otra zona horaria un cambio de hora daría
                -- 95 o 97 horas), y la función fija TimeZone a UTC. El plazo de 168 horas desde la creación está
                -- escrito aquí además de en CaducaEnUtc: app_alta_iniciar_solicitud admite un CaducaEnUtc posterior
                -- a la creación pero inferior a siete días, y esa fila no puede caducar antes de plazo.
                WITH lote AS (
                    SELECT s."Id"
                      FROM public."SolicitudesAlta" s
                     WHERE s."CaducaEnUtc" <= v_ahora
                       AND s."CreadaEnUtc" <= v_ahora - interval '168 hours'
                       AND (s."Estado" IN ('Iniciada', 'CorreoVerificado', 'DatosCompletos')
                            OR (s."Estado" = 'PendientePago'
                                AND s."UltimoCambioEstadoEnUtc" <= v_ahora - interval '96 hours'))
                     ORDER BY s."CaducaEnUtc", s."Id"
                     LIMIT p_lote
                       FOR UPDATE SKIP LOCKED)
                UPDATE public."SolicitudesAlta" s
                   SET "Estado" = 'Caducada',
                       "UltimoCambioEstadoEnUtc" = v_ahora,
                       "VersionFila" = s."VersionFila" + 1
                  FROM lote
                 WHERE s."Id" = lote."Id"
                   AND s."Estado" IN ('Iniciada', 'CorreoVerificado', 'DatosCompletos', 'PendientePago');
                GET DIAGNOSTICS v_filas = ROW_COUNT;
                RETURN v_filas;
            END;
            $$;

            CREATE FUNCTION public.app_alta_borrar_datos_personales(p_lote integer) RETURNS integer
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                SET TimeZone TO 'UTC'
                AS $$
            DECLARE
                v_ahora timestamp with time zone;
                v_corte timestamp with time zone;
                v_ids uuid[];
                v_filas integer;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: no vería ninguna Solicitud de alta', current_user;
                END IF;
                IF p_lote IS NULL OR p_lote < 1 OR p_lote > 1000 THEN
                    RAISE EXCEPTION 'El tamaño del lote tiene que estar entre 1 y 1000' USING ERRCODE = '22023';
                END IF;

                v_ahora := pg_catalog.clock_timestamp();
                v_corte := v_ahora - interval '720 hours';

                -- Los Id se bloquean primero y las dos escrituras van sobre ese mismo conjunto: las aceptaciones
                -- se borran exactamente para las Solicitudes de alta que se limpian.
                SELECT pg_catalog.array_agg(x."Id") INTO v_ids
                  FROM (SELECT s."Id"
                          FROM public."SolicitudesAlta" s
                         WHERE s."Estado" = 'Caducada'
                           AND s."DatosPersonalesBorradosEnUtc" IS NULL
                           AND s."CreadaEnUtc" <= v_corte
                         ORDER BY s."CreadaEnUtc", s."Id"
                         LIMIT p_lote
                           FOR UPDATE SKIP LOCKED) x;
                IF v_ids IS NULL THEN
                    RETURN 0;
                END IF;

                DELETE FROM public."AceptacionesSolicitudAlta" a
                 WHERE a."SolicitudAltaId" = ANY (v_ids);

                UPDATE public."SolicitudesAlta" s
                   SET "Correo" = NULL,
                       "CorreoNormalizado" = NULL,
                       "HashContrasena" = NULL,
                       "HashTokenVerificacion" = NULL,
                       "TokenVerificacionCaducaEnUtc" = NULL,
                       "IpOrigen" = NULL,
                       "UserAgentOrigen" = NULL,
                       "RazonSocial" = NULL,
                       "CifNif" = NULL,
                       "DomicilioFiscal" = NULL,
                       "Telefono" = NULL,
                       "CheckoutSessionId" = NULL,
                       "DatosPersonalesBorradosEnUtc" = v_ahora,
                       "VersionFila" = s."VersionFila" + 1
                 WHERE s."Id" = ANY (v_ids)
                   AND s."Estado" = 'Caducada'
                   AND s."DatosPersonalesBorradosEnUtc" IS NULL;
                GET DIAGNOSTICS v_filas = ROW_COUNT;

                IF v_filas > 0 THEN
                    INSERT INTO public."TrazasPurga" ("Purga", "OcurridaEnUtc", "CorteUtc", "Filas", "Rol")
                    VALUES ('SolicitudesAlta', pg_catalog.clock_timestamp(), v_corte, v_filas,
                            CASE WHEN pg_catalog.current_setting('role') = 'cae_app_runtime'
                                       OR (pg_catalog.current_setting('role') = 'none' AND session_user = 'cae_app_runtime')
                                 THEN 'cae_app_runtime' ELSE 'otro' END);
                END IF;
                RETURN v_filas;
            END;
            $$;

            REVOKE ALL ON FUNCTION public.app_alta_caducar_solicitudes(integer) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_alta_caducar_solicitudes(integer) TO cae_app_runtime;
            REVOKE ALL ON FUNCTION public.app_alta_borrar_datos_personales(integer) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_alta_borrar_datos_personales(integer) TO cae_app_runtime;

            -- Con FORCE y sin políticas solo escribe quien evita la RLS: el propietario de cada función tiene que
            -- poder hacerlo, o el trabajo fallaría entero y más tarde, ya en producción.
            DO $comprobacion$
            DECLARE
                v_incumplen text;
            BEGIN
                SELECT string_agg(p.oid::regprocedure::text, ', ') INTO v_incumplen
                  FROM pg_catalog.pg_proc p
                  JOIN pg_catalog.pg_roles r ON r.oid = p.proowner
                 WHERE p.oid IN ('public.app_alta_caducar_solicitudes(integer)'::regprocedure,
                                 'public.app_alta_borrar_datos_personales(integer)'::regprocedure)
                   AND NOT ((r.rolsuper OR r.rolbypassrls)
                            AND pg_catalog.has_table_privilege(p.proowner, 'public."SolicitudesAlta"', 'SELECT')
                            AND pg_catalog.has_table_privilege(p.proowner, 'public."SolicitudesAlta"', 'UPDATE')
                            AND pg_catalog.has_table_privilege(p.proowner, 'public."AceptacionesSolicitudAlta"', 'DELETE')
                            AND pg_catalog.has_table_privilege(p.proowner, 'public."TrazasPurga"', 'INSERT'));
                IF v_incumplen IS NOT NULL THEN
                    RAISE EXCEPTION 'SolicitudesAlta: el propietario de % no puede escribir la Solicitud de alta ni su traza', v_incumplen;
                END IF;
            END
            $comprobacion$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // No descartar silenciosamente evidencia ya generada al revertir la migración.
        // La comprobación tiene que ver todas las trazas. Con FORCE y sin políticas, ni el propietario evita la RLS: un
        // migrador que no sea superusuario ni tenga BYPASSRLS vería cero filas. Por eso quita FORCE antes de contar
        // (precedente: AnadeSenalesInbound): solo puede el propietario de la tabla o un miembro con INHERIT de su rol, y
        // cualquier otro rol falla aquí, cerrado, como fallaría después al cambiar la restricción. La negativa por
        // row_security_active es defensa: si la RLS siguiera activa, se niega en vez de contar cero. Todo va en la
        // transacción de la migración, con la tabla bloqueada hasta el final: si la guarda aborta, el ALTER se deshace; si
        // no aborta, la tabla sigue existiendo y FORCE se repone justo después de contar.
        migrationBuilder.Sql("""
            LOCK TABLE public."TrazasPurga" IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE ONLY public."TrazasPurga" NO FORCE ROW LEVEL SECURITY;
            DO $$ BEGIN
                IF pg_catalog.row_security_active('public."TrazasPurga"'::regclass) THEN
                    RAISE EXCEPTION 'CaducidadYBorradoSolicitudesAlta no se revierte: el rol % sigue sujeto a la RLS de TrazasPurga y no vería todas las trazas.', current_user
                        USING ERRCODE = '42501';
                END IF;
                IF EXISTS (SELECT 1 FROM public."TrazasPurga" WHERE "Purga" = 'SolicitudesAlta') THEN
                    RAISE EXCEPTION 'No se puede eliminar la evidencia de purgas de Solicitudes de alta';
                END IF;
            END $$;
            ALTER TABLE ONLY public."TrazasPurga" FORCE ROW LEVEL SECURITY;
            DROP FUNCTION public.app_alta_borrar_datos_personales(integer);
            DROP FUNCTION public.app_alta_caducar_solicitudes(integer);
            ALTER TABLE public."TrazasPurga" DROP CONSTRAINT "CK_TrazasPurga_Purga";
            ALTER TABLE public."TrazasPurga" ADD CONSTRAINT "TrazasPurga_Purga_check"
                CHECK ("Purga" IN ('IniciosSesion', 'SesionesUsuario', 'RegistrosAuditoria'));
            """);
    }
}
