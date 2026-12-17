using Microsoft.EntityFrameworkCore.Migrations;

using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class VeredictosTecPorNivel : Migration
    {
        private const string Firma = "public.app_inbound_tec_veredictos()";
        private const string Nueva = "public.app_inbound_tec_veredictos_v2()";
        private static string Anterior => new AnadeTratamientoRequisitosReingresoInbound().UpOperations
            .OfType<SqlOperation>().Select(o => o.Sql.ReplaceLineEndings("\n"))
            .Single(s => s.StartsWith("CREATE OR REPLACE FUNCTION " + Firma, StringComparison.Ordinal));

        private static string CrearVersion(string cuerpo) => $$"""
            DO $migracion$
            DECLARE
                propietario name;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT propietario
                  FROM pg_catalog.pg_proc p WHERE p.oid = '{{Firma}}'::regprocedure;
                {{UnaSolaVez(cuerpo, "CREATE OR REPLACE FUNCTION " + Firma, "CREATE FUNCTION " + Nueva)}}
                REVOKE ALL ON FUNCTION {{Nueva}} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION {{Nueva}} TO cae_app_runtime;
                EXECUTE pg_catalog.format('ALTER FUNCTION {{Nueva}} OWNER TO %I', propietario);
            END
            $migracion$;
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var sql = UnaSolaVez(Anterior, "\"TipoTceAdmiteTolerancia\" boolean)",
                "\"TipoTceAdmiteTolerancia\" boolean, \"Revisiones\" text)");
            // Conservar los filtros de la evidencia y limitar los niveles a los ya visibles por X-2.
            sql = UnaSolaVez(sql, "RETURN QUERY", """
                RETURN QUERY
                WITH visibles AS MATERIALIZED (
                    SELECT n."ContratoAccesoId", n."RequisitoId", n."TipoDocumentoId", n."Entidad", n."NoAplicaSujetoIds"
                      FROM public.app_inbound_tec_requerimientos() n
                     WHERE EXISTS (SELECT 1 FROM public."RevalidacionesRequisitoInbound" z WHERE z."TenantOrigenId" = v_tec)
                )
                """.ReplaceLineEndings("\n"));
            const string desde = "FROM public.\"EvidenciasInbound\" e";
            migrationBuilder.Sql(CrearVersion(UnaSolaVez(sql, desde, """
                , CASE WHEN e."Estado" = 'Aceptada' AND NOT e."SoloConclusionAptitud" AND NOT td."SoloConclusionAptitud"
                         AND td."Sensibilidad" IN ('SinDatosPersonales', 'DatosPersonales')
                    THEN (
                        SELECT jsonb_agg(jsonb_build_object('RequisitoId', x.requisito, 'Estado', x.estado, 'FechaUtc', x.fecha,
                                                          'Conservada', x.conservada)
                                         ORDER BY x.requisito)::text
                          FROM (
                              SELECT DISTINCT ON (s."RequisitoId") s."RequisitoId" AS requisito,
                                     p."Estado" <> 'Activa' OR p."EstaEliminado" AS conservada,
                                     CASE WHEN s."VersionEvidencia" <> e."Version" OR d."Id" IS NULL THEN 'Pendiente'
                                          WHEN d."Tipo" = 'Validado' THEN 'Validada'
                                          WHEN d."CausaRechazo" = 'Incompleto' THEN 'Incompleta'
                                          ELSE 'Rechazada' END AS estado,
                                     CASE WHEN s."VersionEvidencia" = e."Version"
                                          THEN coalesce(d."CerradaEnUtc", s."SolicitadaEnUtc")
                                          ELSE s."SolicitadaEnUtc" END AS fecha
                                FROM public."RevalidacionesRequisitoInbound" s
                                JOIN public."RequisitosPlantilla" r ON r."TenantId" = s."TenantId" AND r."Id" = s."RequisitoId"
                                  AND r."VersionTambienExistentes" = s."RevisionId" AND r."Activo"
                                JOIN public."ParticipacionesContratoAcceso" p ON p."TenantId" = s."TenantId"
                                  AND p."ContratoAccesoId" = s."ContratoAccesoId" AND p."Id" = s."ParticipacionId"
                                  AND p."TenantContratistaId" = v_tec
                                JOIN visibles n ON n."ContratoAccesoId" = s."ContratoAccesoId" AND n."RequisitoId" = s."RequisitoId"
                                  AND n."TipoDocumentoId" = s."TipoDocumentoId"
                                LEFT JOIN public."DecisionesRevalidacionInbound" d ON d."TenantId" = s."TenantId"
                                  AND d."RevalidacionId" = s."Id" AND d."Estado" = 'Materializado'
                               WHERE s."TenantId" = e."TenantId" AND s."ContratoAccesoId" = e."ContratoAccesoId"
                                 AND s."TenantOrigenId" = v_tec AND s."EvidenciaId" = e."Id"
                                 AND s."DocumentoOrigenId" = e."DocumentoOrigenId" AND s."TipoDocumentoId" = e."TipoDocumentoId"
                                 AND ((n."Entidad" = 'Empresa' AND e."TrabajadorOrigenId" IS NULL)
                                   OR (n."Entidad" = 'Trabajador' AND e."TrabajadorOrigenId" IS NOT NULL
                                       AND NOT (e."TrabajadorOrigenId" = ANY(coalesce(n."NoAplicaSujetoIds", '{}'::uuid[])))))
                               ORDER BY s."RequisitoId",
                                        (NOT p."EstaEliminado" AND p."Estado" = 'Activa' AND p."FechaAlta" <= v_hoy) DESC,
                                        CASE WHEN s."VersionEvidencia" <> e."Version" THEN 0
                                             WHEN d."Tipo" = 'Rechazado' THEN 1 ELSE 2 END,
                                        s."SolicitadaEnUtc" DESC, s."Id" DESC
                          ) x
                    ) END
                FROM public."EvidenciasInbound" e
                """.ReplaceLineEndings("\n"))));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Una versión anterior presentaría la aceptación original como si cubriese todos los niveles.
            migrationBuilder.Sql("""
                ALTER TABLE public."RevalidacionesRequisitoInbound"
                    ADD CONSTRAINT "CK_Reversion_SinRevisionesTec" CHECK (false);
                ALTER TABLE public."RevalidacionesRequisitoInbound"
                    DROP CONSTRAINT "CK_Reversion_SinRevisionesTec";
                """);
            migrationBuilder.Sql($"DROP FUNCTION {Nueva};");
        }
    }
}
