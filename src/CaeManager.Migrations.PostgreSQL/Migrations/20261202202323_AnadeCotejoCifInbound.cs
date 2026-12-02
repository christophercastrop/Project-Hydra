using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Cotejo de CIF del alta de una Empresa contratista (B-07a; Q-2 del 2026-11-12; cruce X-5 del plan de backend Inbound):
    /// cuando la Gestora CAE del Tenant TCE escribe un CIF, <c>app_inbound_empresa_por_cif(p_cif)</c> le dice si ese CIF ya
    /// tiene un Tenant TEC en TALVEG y le da solo dos datos de identificación (razón social y CIF), nunca domicilio,
    /// contactos, Trabajadores ni documentos: antes de que el Tenant TEC confirme no existe ningún consentimiento suyo. No
    /// vincula nada. Reglas de la decisión de Chris del 2026-12-02 sobre B-07 (DECISION_LOG, «B-07: cotejo del CIF del
    /// Tenant TEC»).
    /// <para>
    /// Qué cuenta como coincidencia: el Tenant cuyo CIF de Tenant propietario (<c>CifsPropietarioTenant</c>, con índice
    /// único global y cerrada a los roles de la aplicación) es <c>p_cif</c>, marcado como participante TEC
    /// (<c>"EsParticipanteTec"</c>), en estado <c>Activo</c>, con un estado comercial distinto de <c>Suspendida</c>, que no es
    /// el de plataforma ni el que pregunta, y con exactamente una Empresa propia no eliminada, de la que sale la razón social.
    /// El CIF de esa Empresa propia (<c>Empresas."Cif"</c>) no se mira: el Tenant TEC puede reescribirlo, y con él suplantaría
    /// a una empresa ajena u ocultaría a otro Tenant TEC volviendo ambiguo su CIF. Falla cerrado (no devuelve nada) si el
    /// Tenant no tiene CIF de Tenant propietario declarado, si está suspendido, con la suscripción suspendida o sin marca, si
    /// no tiene exactamente una Empresa propia (la misma regla que <c>LecturaInboundEmpresaPropiaUnica</c>), y si el
    /// identificador es de una persona física (DNI o NIE): para un autónomo, la razón social es su nombre.
    /// </para>
    /// <para>
    /// Premisas que esta migración no cierra. (1) Hoy ningún código escribe <c>CifsPropietarioTenant</c>: ni el alta autónoma
    /// (que aún no crea Tenants) ni ninguna migración la rellena, y los Tenants ya existentes, también los marcados como
    /// participantes TEC, no tienen fila. Hasta que exista ese escritor el cotejo no encuentra a nadie (falla cerrado), y la
    /// acreditación vale lo que valga ese escritor: tiene que comprobar que quien declara el CIF lo controla antes de
    /// insertarlo. (2) La razón social es la que el Tenant TEC declara en su Empresa propia y puede reescribirla: la
    /// aplicación la presenta como dato declarado y editable, nunca como acreditado.
    /// </para>
    /// <para>
    /// Traza y límite en <c>ConsultasCifInbound</c>: cada cotejo admitido deja una fila <c>Consultante</c> en el Tenant TCE (con
    /// su Usuario, el CIF y si hubo coincidencia) y, con coincidencia, una fila <c>Consultado</c> en el Tenant TEC (qué Tenant
    /// TCE cotejó, sin Usuario). Las filas <c>Consultante</c> son el contador: con <see cref="LimiteCotejosPorUsuarioHora"/>
    /// cotejos de un Usuario en la última hora, sumados entre todos los Tenants TCE que opera, o con
    /// <see cref="LimiteCotejosPorTenantDia"/> del Tenant TCE en las últimas 24 horas, el cotejo se rechaza con 54000 antes de
    /// buscar. El recuento por Usuario cruza Tenants, así que la RLS no lo permite desde la aplicación y va aquí. Se cuenta bajo
    /// dos candados transaccionales, primero el del Usuario y después el del Tenant TCE (siempre en ese orden, sin ciclo
    /// posible), para que dos cotejos a la vez no pasen los dos. Eso solo vale en READ COMMITTED, donde cada sentencia ve lo
    /// confirmado tras tomar el candado; en REPEATABLE READ o SERIALIZABLE la instantánea puede ser anterior, y la función
    /// rechaza esa llamada con 25000 antes de contar. Un cotejo sin coincidencia también cuenta: es el que sirve
    /// para enumerar CIF. Un cotejo rechazado por el límite no deja fila (la excepción deshace la sentencia), y la fila
    /// <c>Consultante</c> guarda el identificador tal como se escribió, también el DNI o NIE de un autónomo. Las filas son del
    /// Tenant en que están (su Tenant propietario) y entran, a propósito, en la exportación completa de ese Tenant: el Tenant
    /// TCE exporta sus cotejos con sus Usuarios y el Tenant TEC, qué Tenants TCE cotejaron su CIF. Plazo de
    /// retención decidido: 12 meses, salvo otro criterio de Legal y cumplimiento; la purga va en un incremento posterior.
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
        // Decisión de Chris del 2026-12-02 (B-07, límites): 30 cotejos por Usuario y hora, sumados entre todos los Tenants
        // TCE que opera ese Usuario.
        public const int LimiteCotejosPorUsuarioHora = 30;

        // Decisión de Chris del 2026-12-02 (B-07, límites): 200 cotejos por Tenant TCE al día (ventana de 24 horas).
        public const int LimiteCotejosPorTenantDia = 200;

        public static string CreaFuncionEmpresaPorCif { get; } =
            $$"""
            CREATE FUNCTION public.app_inbound_empresa_por_cif(p_cif text)
                RETURNS TABLE("RazonSocial" text, "Cif" text)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tce uuid;
                v_usuario uuid;
                v_ahora timestamp with time zone;
                v_persona_fisica boolean;
                v_tec uuid;
                v_propias integer := 0;
                v_razon_social text;
                v_encontrado boolean;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: el cotejo de CIF no puede ver el CIF ni la Empresa propia de otro Tenant propietario', current_user;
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

                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'El cotejo de CIF solo se ejecuta en READ COMMITTED: con otra instantánea el límite no se cumple.' USING ERRCODE = '25000';
                END IF;
                -- Primero el candado del Usuario y después el del Tenant TCE, siempre en este orden: el recuento por Usuario
                -- suma entre Tenants TCE y el del Tenant, entre Usuarios, y ninguno de los dos puede pasar a la vez el límite.
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_empresa_por_cif:usuario:' || v_usuario::text, 0));
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_empresa_por_cif:tenant:' || v_tce::text, 0));
                v_ahora := pg_catalog.clock_timestamp();
                IF (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                     WHERE q."Papel" = 'Consultante' AND q."UsuarioConsultanteId" = v_usuario
                       AND q."OcurridoEnUtc" > v_ahora - interval '1 hour') >= {{LimiteCotejosPorUsuarioHora}}
                   OR (SELECT pg_catalog.count(*) FROM public."ConsultasCifInbound" q
                        WHERE q."TenantId" = v_tce AND q."Papel" = 'Consultante'
                          AND q."OcurridoEnUtc" > v_ahora - interval '24 hours') >= {{LimiteCotejosPorTenantDia}} THEN
                    RAISE EXCEPTION 'Límite de cotejos de CIF superado: vuelve a intentarlo más tarde.' USING ERRCODE = '54000';
                END IF;

                IF NOT v_persona_fisica THEN
                    -- CifsPropietarioTenant guarda el CIF ya normalizado (CifPropietarioTenant.Declarar) y su índice único
                    -- global deja como mucho un Tenant por CIF: no hay ambigüedad que resolver.
                    SELECT c."TenantId" INTO v_tec
                      FROM public."CifsPropietarioTenant" c
                      JOIN public."Tenants" t ON t."Id" = c."TenantId"
                     WHERE c."Cif" = p_cif
                       AND t."EsParticipanteTec" AND t."Estado" = 'Activo' AND t."EstadoComercial" <> 'Suspendida'
                       AND NOT t."EsPlataforma" AND t."Id" <> v_tce;
                    IF v_tec IS NOT NULL THEN
                        SELECT pg_catalog.count(*)::integer, (pg_catalog.array_agg(e."RazonSocial"::text))[1]
                          INTO v_propias, v_razon_social
                          FROM public."Empresas" e
                         WHERE e."TenantId" = v_tec AND e."EsPropia" AND NOT e."EstaEliminado";
                    END IF;
                END IF;
                v_encontrado := NOT v_persona_fisica AND v_tec IS NOT NULL AND v_propias = 1;

                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tce, v_tce, v_usuario, p_cif, 'Consultante', v_encontrado, v_ahora);
                IF NOT v_encontrado THEN
                    RETURN;
                END IF;
                INSERT INTO public."ConsultasCifInbound"
                       ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tec, v_tce, NULL, p_cif, 'Consultado', true, v_ahora);
                RETURN QUERY SELECT v_razon_social, p_cif;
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
                name: "IX_ConsultasCifInbound_Papel_UsuarioConsultanteId_OcurridoEnUtc",
                table: "ConsultasCifInbound",
                columns: new[] { "Papel", "UsuarioConsultanteId", "OcurridoEnUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ConsultasCifInbound_TenantId_Papel_OcurridoEnUtc",
                table: "ConsultasCifInbound",
                columns: new[] { "TenantId", "Papel", "OcurridoEnUtc" });

            // RLS con el patrón de RegistrosAcceso. El runtime solo lee: la única escritura es la de la función, con su
            // propietario. Soporte TALVEG y aprovisionamiento no la tocan. Retención decidida de 12 meses; la purga va en un
            // incremento posterior.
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
