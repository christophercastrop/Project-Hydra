using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Da consumidor a <c>app_inbound_tec_veredictos()</c>: la pantalla Requerimientos del Tenant TEC enseña el veredicto del
    /// Tenant TCE (Validado o Rechazado con su motivo) sobre cada documento. <c>EndureceFuncionesDefinerInbound</c> le retiró
    /// <c>EXECUTE</c> hasta que un PR le diera consumidor con la autoridad que le faltaba; este es ese PR. La autoridad se deriva
    /// de dos entradas del DECISION_LOG del 2026-12-08: «Funciones SQL de Inbound entre Tenants» (solo endurecer; quien dé
    /// consumidor vuelve a conceder <c>EXECUTE</c> con la participación vigente) y la que exige la Asignación individual
    /// confirmada para la aptitud, el QR y la entrada. Es la lectura más restrictiva: Trabajador vivo, participación vigente
    /// y asignación Confirmada.
    /// <para>
    /// <b>Qué cambia respecto del texto vigente</b> (el de <see cref="LecturaInboundPorParticipacion"/>, que ya exigía la
    /// participación vigente del Tenant TEC en el contrato):
    /// <list type="bullet">
    /// <item>La evidencia de un Trabajador solo sale si ese Trabajador tiene hoy, en el contrato y en el Centro que el contrato
    /// tiene hoy, una asignación sin retirar y Confirmada, y no está eliminado ni anonimizado: la auxiliar
    /// <c>app_inbound_trabajadores_del_contrato</c> (C4), la misma que usan la lectura del perfil y las credenciales del Tenant
    /// TEC. La evidencia sin Trabajador (documentos de la Empresa contratista) solo exige la participación y el gate.</item>
    /// <item>Devuelve además <c>"TipoDocumentoId"</c>, el tipo del catálogo del Tenant TCE que el validador adjudicó: con el
    /// contrato y el Documento de origen es la clave por la que la Query del Tenant TEC cruza el veredicto con su requerimiento
    /// (contrato, tipo del Tenant TCE, sujeto). No identifica a ninguna persona: ese id ya lo recibe el Tenant TEC por
    /// <c>app_inbound_tec_requerimientos()</c>. Cambiar el tipo de retorno obliga a <c>DROP</c> y <c>CREATE</c>, y por eso la
    /// migración repite los privilegios.</item>
    /// <item>Devuelve la emisión y el vencimiento transcritos en la evidencia para aplicar los plazos del contrato de acceso.</item>
    /// <item>Indica si el tipo adjudicado del catálogo del Tenant TCE admite tolerancia (R-6) al valorar una evidencia Aceptada.</item>
    /// <item>En las filas Aceptadas indica si hay algún rechazo de solo conclusión en el mismo contrato, tipo adjudicado y
    /// sujeto, para aplicar R-6 al requisito entero. El indicador no identifica la evidencia rechazada.</item>
    /// <item>Una evidencia de solo conclusión de aptitud Aceptada no sale: el Tenant TCE la acepta también con la conclusión
    /// «No apto», que la función nunca revela, así que leerla como «Validado» daría al Tenant TEC un verde falso y leer la
    /// conclusión revelaría un dato de salud. Hasta que se decida cómo enseñarla, ese requerimiento sigue «Pendiente de
    /// validar» (<see cref="AptitudAceptadaNoSale"/>). Rechazada sí sale, con su estado y su fecha, como antes.</item>
    /// <item><c>EXECUTE</c> vuelve a <c>cae_app_runtime</c>, como sus hermanas públicas; nunca a Soporte TALVEG ni al
    /// aprovisionamiento ni a <c>PUBLIC</c>.</item>
    /// </list>
    /// Lo demás no cambia: <c>SECURITY DEFINER</c>, <c>search_path</c> fijo, <c>VOLATILE</c>, la guardia de fallo cerrado, el
    /// 42501 sin contexto firmado, el Tenant TEC del contexto y nunca de un parámetro, el gate D10 del contrato y de la línea
    /// Inbound, ninguna columna que identifique a un Gestor CAE (P-4) y la protección de salud: de una evidencia de salud (tipo
    /// fuera de la lista de admisión o llegada como solo conclusión) se ocultan la causa, el motivo, la emisión y el vencimiento
    /// al rechazarla, y de ninguna sale la conclusión de aptitud.
    /// </para>
    /// <para>
    /// <b>Sustituciones.</b> La función no mira los Documentos del Tenant TEC: devuelve el veredicto de cada evidencia, y la
    /// Query solo lo aplica al documento operativo (no sustituido, no eliminado, no anonimizado) del requerimiento.
    /// El veredicto sobre un documento que el Tenant TEC ya sustituyó se queda en ese documento y no pasa al nuevo, que está
    /// «Pendiente de validar» hasta que el Tenant TCE lo valide. Una corrección de fechas conserva el Id del Documento y su
    /// veredicto: la vigencia de una evidencia Aceptada se calcula con las fechas transcritas.
    /// </para>
    /// <para>
    /// <b>Ranura anterior.</b> No llama a la función (no tenía <c>EXECUTE</c>). <b>Down</b> borra la función y la vuelve a
    /// crear con el texto por participación y sin <c>EXECUTE</c> para ningún rol de aplicación, como la dejó
    /// <c>EndureceFuncionesDefinerInbound</c>.
    /// </para>
    /// </summary>
    public partial class LecturaVeredictosTecPorAsignacion : Migration
    {
        /// <summary>La evidencia de un Trabajador exige C4 (asignación vigente y Confirmada, Trabajador vivo); la de la Empresa, no.</summary>
        public const string TrabajadorConAsignacionConfirmada =
            """
            (e."TrabajadorOrigenId" IS NULL
                            OR e."TrabajadorOrigenId" IN (
                                SELECT a.id FROM public.app_inbound_trabajadores_del_contrato(v_tec, c."TenantId", c."Id", c."CentroId") a(id)))
            """;

        /// <summary>Una aptitud de solo conclusión Aceptada puede ser «No apto»: no sale como veredicto.</summary>
        public const string AptitudAceptadaNoSale = """NOT (e."Estado" = 'Aceptada' AND e."SoloConclusionAptitud")""";

        public static readonly string CreaFuncionVeredictosTec =
            $$"""
            DROP FUNCTION public.app_inbound_tec_veredictos();
            CREATE FUNCTION public.app_inbound_tec_veredictos()
                RETURNS TABLE("ContratoAccesoId" uuid, "DocumentoOrigenId" uuid, "TipoDocumentoId" uuid, "Estado" text,
                              "CausaRechazo" text, "MotivoRechazo" text, "FechaVeredictoUtc" timestamp with time zone,
                              "FechaEmision" date, "FechaVencimiento" date, "TipoTceAdmiteTolerancia" boolean,
                              "RequisitoTieneRechazoDeSoloConclusion" boolean)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                RETURN QUERY
                    SELECT e."ContratoAccesoId", e."DocumentoOrigenId", e."TipoDocumentoId", e."Estado"::text,
                           CASE WHEN e."Estado" = 'Rechazada' AND NOT e."SoloConclusionAptitud" AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales')
                                THEN e."CausaRechazo"::text END,
                           CASE WHEN e."Estado" = 'Rechazada' AND NOT e."SoloConclusionAptitud" AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales')
                                THEN e."MotivoRechazo"::text END,
                           CASE WHEN e."Estado" = 'Rechazada' THEN COALESCE(e."RechazadaEnUtc", e."ValidadaEnUtc") ELSE e."ValidadaEnUtc" END,
                           CASE WHEN e."Estado" <> 'Rechazada'
                                  OR (NOT e."SoloConclusionAptitud" AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales'))
                                THEN e."FechaEmision" END,
                           CASE WHEN e."Estado" <> 'Rechazada'
                                  OR (NOT e."SoloConclusionAptitud" AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales'))
                                THEN e."FechaVencimiento" END,
                           CASE WHEN e."Estado" = 'Aceptada'
                                  AND td."Grupo" NOT IN ('FormacionPrl', 'SegurosYMutua', 'VigilanciaDeLaSalud')
                                  AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales')
                                THEN true ELSE false END,
                           e."Estado" = 'Aceptada'
                               AND pg_catalog.bool_or(e."Estado" = 'Rechazada' AND e."SoloConclusionAptitud") OVER (
                                   PARTITION BY e."TenantId", e."ContratoAccesoId", e."TipoDocumentoId", e."TrabajadorOrigenId")
                      FROM public."EvidenciasInbound" e
                      JOIN public."ContratosAcceso" c ON c."TenantId" = e."TenantId" AND c."Id" = e."ContratoAccesoId"
                      JOIN public."TiposDocumento" td ON td."TenantId" = e."TenantId" AND td."Id" = e."TipoDocumentoId"
                     WHERE e."TenantOrigenId" = v_tec
                       AND NOT e."EstaEliminado"
                       AND e."Estado" IN ('Aceptada', 'Rechazada')
                       AND {{AptitudAceptadaNoSale}}
                       AND {{TrabajadorConAsignacionConfirmada}}
                       AND {{LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec}}
                       AND NOT c."EstaEliminado"
                       AND c."Estado" = 'Activo'
                       AND c."FechaCierreReal" IS NULL
                       AND c."FechaInicio" <= v_hoy
                       AND (c."FechaFin" IS NULL OR v_hoy <= c."FechaFin")
                       AND EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                    WHERE pc."TenantId" = c."TenantId" AND pc."Linea" = 'Inbound'
                                      AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                      AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp())
                     ORDER BY e."ContratoAccesoId", e."DocumentoOrigenId";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_veredictos() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_veredictos() TO cae_app_runtime;
            """.ReplaceLineEndings("\n");

        /// <summary>
        /// El Down: la función como la dejaron <see cref="LecturaInboundPorParticipacion"/> (texto) y
        /// <see cref="EndureceFuncionesDefinerInbound"/> (sin <c>EXECUTE</c> para ningún rol de aplicación ni para PUBLIC).
        /// </summary>
        public static string RestauraFuncionSinConsumidor =>
            "DROP FUNCTION public.app_inbound_tec_veredictos();\n"
            + LecturaInboundPorParticipacion.PorParticipacion(AnadeLecturaVeredictosTec.CreaFuncionVeredictosTec) + "\n"
            + "REVOKE ALL ON FUNCTION public.app_inbound_tec_veredictos() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreaFuncionVeredictosTec);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RestauraFuncionSinConsumidor);
        }
    }
}
