using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Cotejo de CIF del alta de una Empresa contratista (B-07a; Q-2 del 2026-11-12; cruce X-5 del plan de backend Inbound):
    /// cuando la Gestora CAE del Tenant TCE escribe un CIF, <c>app_inbound_empresa_por_cif(p_cif)</c> le dice si ese CIF ya
    /// tiene un Tenant TEC en TALVEG y le da solo los tres datos de identificación de la Empresa (razón social, CIF y domicilio
    /// fiscal), nunca contactos, Trabajadores ni documentos: antes de que el Tenant TEC confirme no existe ningún consentimiento
    /// suyo. No vincula nada.
    /// <para>
    /// Qué cuenta como coincidencia: un Tenant marcado como participante TEC (<c>"EsParticipanteTec"</c>), en estado
    /// <c>Activo</c>, que no es el de plataforma ni el que pregunta, con exactamente una Empresa propia no eliminada, cuyo CIF
    /// normalizado es <c>p_cif</c>. Falla cerrado (no devuelve nada) si el Tenant TEC está suspendido o sin marca, si tiene dos
    /// o más Empresas propias (la misma regla que <c>LecturaInboundEmpresaPropiaUnica</c>), si dos Tenants TEC casan con el
    /// mismo CIF, y si el identificador es de una persona física (DNI o NIE): para un autónomo, razón social y domicilio son
    /// su nombre y su casa, y esa revelación queda pendiente de decisión. El domicilio fiscal sale nulo: la Empresa no guarda
    /// todavía ese dato y la columna queda en el contrato para cuando exista. «Suspendido» es aquí <c>Tenants."Estado"</c>
    /// (<c>Activo</c> o <c>Suspendido</c>); el estado comercial de la suscripción (<c>EstadoComercial</c>, por ejemplo
    /// <c>Suspendida</c> al acabar el impago) no se mira, y si también debe ocultar al Tenant TEC está pendiente de decisión.
    /// </para>
    /// <para>
    /// Traza y límite en <c>ConsultasCifInbound</c>: cada cotejo admitido deja una fila <c>Consultante</c> en el Tenant TCE (con
    /// su Usuario, el CIF y si hubo coincidencia) y, con coincidencia, una fila <c>Consultado</c> en el Tenant TEC (qué Tenant
    /// TCE cotejó, sin Usuario). Las filas <c>Consultante</c> son el contador: más de <see cref="LimiteCotejosPorUsuarioHora"/>
    /// por Usuario en una hora o de <see cref="LimiteCotejosPorTenantDia"/> por Tenant TCE en 24 horas, y el cotejo se rechaza
    /// con 54000 antes de buscar. El recuento va bajo un candado transaccional por Tenant TCE, para que dos cotejos a la vez no
    /// pasen los dos. Un cotejo sin coincidencia también cuenta: es el que sirve para enumerar CIF. Un cotejo rechazado por el
    /// límite no deja fila (la excepción deshace la sentencia), y la fila <c>Consultante</c> guarda el identificador tal como se
    /// escribió, también el DNI o NIE de un autónomo; la tabla no tiene todavía plazo de retención ni purga.
    /// </para>
    /// <para>
    /// Mismo contrato que <c>app_inbound_tec_credenciales()</c> y <c>app_inbound_tec_ingresos()</c>: plpgsql
    /// <c>SECURITY DEFINER</c> con el propietario de las migraciones, <c>search_path</c> fijo y nombres cualificados; si su
    /// propietario no evita la RLS, falla cerrada; sin contexto firmado con Tenant y usuario, 42501. El Tenant que pregunta sale
    /// de <c>app_ctx_tenant_id()</c>, nunca de un parámetro, y debe tener la línea Inbound vigente (42501 si no). La capacidad
    /// del Gestor CAE (dar de alta Empresas contratistas) la comprueba la aplicación (B-07b). <c>EXECUTE</c> solo para
    /// <c>cae_app_runtime</c>. La tabla se crea con RLS <c>aislamiento_tenant</c> y el runtime solo la lee: ni inserta, ni
    /// cambia, ni borra, así que no puede inventar filas ni borrar las ya confirmadas. Aditiva: la ranura anterior no conoce ni
    /// la tabla ni la función.
    /// </para>
    /// <para>
    /// Límite de la garantía: la función escribe la traza y el contador en la transacción de quien la llama. Si quien llama la
    /// ejecuta dentro de una transacción o de un SAVEPOINT y después la deshace, se deshacen también las filas de
    /// <c>ConsultasCifInbound</c>, y ese cotejo ni queda trazado ni cuenta para el límite, aunque su resultado ya se haya
    /// leído. Por eso el adaptador de la aplicación (B-07b) tiene que llamarla en su propia sentencia confirmada, fuera de toda
    /// transacción ambiente, y rechazar la llamada si hay una abierta, como ya hace <c>LectorDocumentosInboundEnBase</c> con
    /// las lecturas que dejan traza. Riesgo residual que esta migración no cierra: quien ejecute SQL arbitrario como
    /// <c>cae_app_runtime</c> (una inyección SQL) puede cotejar CIF sin traza ni límite envolviendo la llamada en una
    /// transacción que deshace.
    /// </para>
    /// </summary>
    public partial class AnadeCotejoCifInbound : Migration
    {
        // shortcut: límites de frecuencia conservadores sin decisión de producto (B-07); se fijan con Chris o se pasan a
        // ParametrosSistema cuando haya datos de uso real del alta de Empresas contratistas.
        public const int LimiteCotejosPorUsuarioHora = 30;

        // shortcut: ver LimiteCotejosPorUsuarioHora.
        public const int LimiteCotejosPorTenantDia = 200;

        public static string CreaFuncionEmpresaPorCif { get; } =
            $$"""
            CREATE FUNCTION public.app_inbound_empresa_por_cif(p_cif text)
                RETURNS TABLE("RazonSocial" text, "Cif" text, "DomicilioFiscal" text)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
                v_usuario uuid;
                v_ahora timestamp with time zone;
                v_persona_fisica boolean;
                v_coincidencias integer := 0;
                v_tec uuid;
                v_razon_social text;
                v_encontrado boolean;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: el cotejo de CIF no puede ver las Empresas de otro Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se coteja ningún CIF.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                IF NOT EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp()) THEN
                    RAISE EXCEPTION 'El Tenant del contexto no tiene la línea Inbound vigente: no coteja CIF.' USING ERRCODE = '42501';
                END IF;
                -- Ya normalizado por la aplicación (ValidadorIdentificacion): solo la forma de un NIF de empresa, un DNI o un NIE.
                -- Listas explícitas y no rangos, que dependen de la intercalación de la base.
                IF p_cif IS NULL OR p_cif !~ '^([ABCDEFGHJNPQRSUVW][0123456789]{7}[0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ]|[0123456789]{8}[ABCDEFGHIJKLMNOPQRSTUVWXYZ]|[XYZ][0123456789]{7}[ABCDEFGHIJKLMNOPQRSTUVWXYZ])$' THEN
                    RAISE EXCEPTION 'El CIF no está normalizado o no tiene la forma de una identificación fiscal española' USING ERRCODE = '22023';
                END IF;
                v_persona_fisica := p_cif !~ '^[ABCDEFGHJNPQRSUVW]';

                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_empresa_por_cif:' || v_tce::text, 0));
                v_ahora := pg_catalog.clock_timestamp();
                IF (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                     WHERE q."TenantId" = v_tce AND q."Papel" = 'Consultante' AND q."UsuarioConsultanteId" = v_usuario
                       AND q."OcurridoEnUtc" > v_ahora - interval '1 hour') >= {{LimiteCotejosPorUsuarioHora}}
                   OR (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                        WHERE q."TenantId" = v_tce AND q."Papel" = 'Consultante'
                          AND q."OcurridoEnUtc" > v_ahora - interval '24 hours') >= {{LimiteCotejosPorTenantDia}} THEN
                    RAISE EXCEPTION 'Límite de cotejos de CIF superado: vuelve a intentarlo más tarde.' USING ERRCODE = '54000';
                END IF;

                IF NOT v_persona_fisica THEN
                    -- Empresas."Cif" se guardó con Trim y mayúsculas, no siempre normalizado: se reduce a [0-9A-Z] como en
                    -- app_alta_completar_datos_organizacion.
                    SELECT pg_catalog.count(*)::integer, (pg_catalog.array_agg(e."TenantId"))[1], (pg_catalog.array_agg(e."RazonSocial"::text))[1]
                      INTO v_coincidencias, v_tec, v_razon_social
                      FROM public."Empresas" e
                      JOIN public."Tenants" t ON t."Id" = e."TenantId"
                      CROSS JOIN LATERAL (SELECT pg_catalog.regexp_replace(
                                                 pg_catalog.translate(e."Cif", 'abcdefghijklmnopqrstuvwxyz', 'ABCDEFGHIJKLMNOPQRSTUVWXYZ'),
                                                 '[^0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ]', '', 'g') AS limpio) n
                     WHERE t."EsParticipanteTec" AND t."Estado" = 'Activo' AND NOT t."EsPlataforma" AND t."Id" <> v_tce
                       AND e."EsPropia" AND NOT e."EstaEliminado" AND e."Cif" IS NOT NULL
                       AND n.limpio = p_cif
                       AND (SELECT pg_catalog.count(*) FROM public."Empresas" e2
                             WHERE e2."TenantId" = e."TenantId" AND e2."EsPropia" AND NOT e2."EstaEliminado") = 1;
                END IF;
                v_encontrado := NOT v_persona_fisica AND v_coincidencias = 1;

                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tce, v_tce, v_usuario, p_cif, 'Consultante', v_encontrado, v_ahora);
                IF NOT v_encontrado THEN
                    RETURN;
                END IF;
                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tec, v_tce, NULL, p_cif, 'Consultado', true, v_ahora);
                RETURN QUERY SELECT v_razon_social, p_cif, NULL::text;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_empresa_por_cif(text) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_empresa_por_cif(text) TO cae_app_runtime;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConsultasCifInbound",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantConsultanteId = table.Column<Guid>(type: "uuid", nullable: false),
                    UsuarioConsultanteId = table.Column<Guid>(type: "uuid", nullable: true),
                    Cif = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Papel = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Encontrado = table.Column<bool>(type: "boolean", nullable: false),
                    OcurridoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsultasCifInbound", x => x.Id);
                    table.CheckConstraint("CK_ConsultasCifInbound_CifNormalizado", "\"Cif\" ~ '^[0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ]{1,20}$'");
                    table.CheckConstraint("CK_ConsultasCifInbound_FormaPorPapel", "(\"Papel\" = 'Consultante' AND \"TenantConsultanteId\" = \"TenantId\" AND \"UsuarioConsultanteId\" IS NOT NULL) OR (\"Papel\" = 'Consultado' AND \"TenantConsultanteId\" <> \"TenantId\" AND \"UsuarioConsultanteId\" IS NULL AND \"Encontrado\")");
                    table.CheckConstraint("CK_ConsultasCifInbound_PapelValido", "\"Papel\" IN ('Consultante', 'Consultado')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConsultasCifInbound_TenantId_Papel_UsuarioConsultanteId_Ocu~",
                table: "ConsultasCifInbound",
                columns: new[] { "TenantId", "Papel", "UsuarioConsultanteId", "OcurridoEnUtc" });

            // RLS con el patrón de RegistrosAcceso. El runtime solo lee: la única escritura es la de la función, con su
            // propietario. Soporte TALVEG y aprovisionamiento no la tocan. Sin purga: el plazo de retención está sin decidir.
            migrationBuilder.Sql("""
                ALTER TABLE public."ConsultasCifInbound" ENABLE ROW LEVEL SECURITY;
                ALTER TABLE ONLY public."ConsultasCifInbound" FORCE ROW LEVEL SECURITY;
                CREATE POLICY aislamiento_tenant ON public."ConsultasCifInbound"
                    USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                    WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
                REVOKE ALL ON TABLE public."ConsultasCifInbound" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT SELECT ON TABLE public."ConsultasCifInbound" TO cae_app_runtime;
                """);

            migrationBuilder.Sql(CreaFuncionEmpresaPorCif);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_empresa_por_cif(text);");

            migrationBuilder.DropTable(
                name: "ConsultasCifInbound");
        }
    }
}
