using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-29 (Información del Centro con acuse, RD 171/2004 art. 7): documentos y versiones del Tenant TCE y acuses de las
    /// Empresas contratistas, los tres con el Tenant TCE como Tenant propietario y RLS por Tenant.
    /// <para>
    /// <b>Privilegios.</b> El runtime inserta documentos y versiones, solo actualiza el token de concurrencia del documento y
    /// el estado de la versión sustituida, y solo LEE los acuses: no tiene <c>INSERT</c> ni <c>UPDATE</c> sobre
    /// <c>AcusesInformacionCentro</c>, así que el Tenant TCE no puede fabricar un acuse. Soporte solo lee. Una versión
    /// sustituida no vuelve a publicarse (<see cref="SustitucionIrreversible"/>).
    /// </para>
    /// <para>
    /// <b>Funciones del Tenant TEC</b>, todas <c>SECURITY DEFINER</c> con la guardia de FalloCerradoLecturaInbound justo tras
    /// el único <c>BEGIN</c>, la del contexto firmado (42501), el Tenant TEC y el usuario tomados del contexto y nunca de un
    /// parámetro, <c>search_path</c> fijo y <c>REVOKE</c> a <c>PUBLIC</c> y a los tres roles de aplicación. Nacen sin
    /// <c>EXECUTE</c> para nadie (decisión del 2026-12-08: sin consumidor, sin <c>EXECUTE</c>); el <c>GRANT</c> a <c>cae_app_runtime</c>
    /// llega con su primer consumidor, en la PR de Application. El alcance es el de la lectura efectiva: un documento de un Centro
    /// no dado de baja con un contrato de acceso del Tenant TCE cuya auxiliar <c>app_inbound_tenant_contratista_del_contrato</c>
    /// devuelve hoy el Tenant TEC del contexto (Participación vigente vinculada a un único Tenant TEC, contrato en vigor y línea
    /// Inbound del Tenant TCE). La auxiliar se llama y no se copia. «Contrato en vigor» incluye el <c>Finalizado</c> hasta su
    /// cierre real, inclusive: esos días dan lectura documental, también de la Información del Centro y de su acuse
    /// (decisión de Chris del 2026-12-10, R1-01), aunque ya no cuenten para la aptitud, la portería ni las credenciales.
    /// <list type="bullet">
    /// <item><c>app_inbound_tec_informacion_centro()</c>: la versión publicada de cada documento a su alcance y su propio acuse,
    /// sin la referencia del archivo.</item>
    /// <item><c>app_inbound_tec_archivo_informacion_centro(p_version)</c>: el Tenant propietario y la referencia del PDF de una
    /// versión publicada a su alcance, para el adaptador que abre el almacén del Tenant TCE.</item>
    /// <item><c>app_inbound_tec_acusar_informacion_centro(p_version, p_firmante_nombre, p_firmante_cargo)</c>: inserta el acuse
    /// de la versión publicada (idempotente). Bloquea la versión con <c>FOR SHARE</c> para que no se acuse una versión que se
    /// está sustituyendo. Una versión inexistente, sustituida o fuera de alcance da el mismo error (P0002), sin revelar cuál.</item>
    /// </list>
    /// </para>
    /// <para>Compatibilidad: aditiva. La ranura anterior no conoce las tablas ni las funciones. El Down las borra.</para>
    /// </summary>
    public partial class AnadeInformacionCentroConAcuse : Migration
    {
        public const string PrivilegiosYRls =
            """
            ALTER TABLE public."DocumentosInformacionCentro" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."DocumentosInformacionCentro" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."DocumentosInformacionCentro"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."DocumentosInformacionCentro" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."DocumentosInformacionCentro" TO cae_app_runtime;
            GRANT UPDATE ("Version") ON TABLE public."DocumentosInformacionCentro" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."DocumentosInformacionCentro" TO cae_app_soporte;

            ALTER TABLE public."VersionesInformacionCentro" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."VersionesInformacionCentro" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."VersionesInformacionCentro"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."VersionesInformacionCentro" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT, INSERT ON TABLE public."VersionesInformacionCentro" TO cae_app_runtime;
            GRANT UPDATE ("Estado", "SustituidaEnUtc") ON TABLE public."VersionesInformacionCentro" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."VersionesInformacionCentro" TO cae_app_soporte;

            ALTER TABLE public."AcusesInformacionCentro" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."AcusesInformacionCentro" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."AcusesInformacionCentro"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."AcusesInformacionCentro" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT ON TABLE public."AcusesInformacionCentro" TO cae_app_runtime;
            GRANT SELECT ON TABLE public."AcusesInformacionCentro" TO cae_app_soporte;
            """;

        /// <summary>
        /// La sustitución de una versión es irreversible, como en el agregado (solo Publicada → Sustituida). El permiso por
        /// columna deja al runtime escribir <c>Estado</c> y <c>SustituidaEnUtc</c> en los dos sentidos, y el índice único parcial
        /// solo impide dos publicadas a la vez: sin esta guarda, el runtime del Tenant TCE podría volver a publicar una versión
        /// sustituida y devolver a la vista del Tenant TEC el acuse que dio sobre ella (revisión Codex de la #430). Un
        /// <c>BEFORE UPDATE</c> por fila con <c>WHEN</c> vigila el valor final de la fila, lo cambie quien lo cambie.
        /// </summary>
        public const string SustitucionIrreversible =
            """
            CREATE FUNCTION public.version_informacion_centro_sustitucion_irreversible() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                RAISE EXCEPTION 'La versión % de la Información del Centro ya está sustituida: ni vuelve a publicarse ni cambia su sustitución.', OLD."Id"
                    USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VersionesInformacionCentro_SustitucionIrreversible';
            END;
            $$;

            CREATE TRIGGER "TR_VersionesInformacionCentro_SustitucionIrreversible" BEFORE UPDATE ON public."VersionesInformacionCentro"
                FOR EACH ROW
                WHEN (OLD."Estado" = 'Sustituida'
                      AND (NEW."Estado" IS DISTINCT FROM OLD."Estado"
                           OR NEW."SustituidaEnUtc" IS DISTINCT FROM OLD."SustituidaEnUtc"))
                EXECUTE FUNCTION public.version_informacion_centro_sustitucion_irreversible();
            """;

        /// <summary>La de <c>AcuseInformacionCentro.LongitudMaximaFirmante</c> (lo comprueba InformacionCentroEsquemaTests).</summary>
        public const int LongitudMaximaFirmante = 200;

        /// <summary>
        /// Alcance del Tenant TEC del contexto sobre el documento <c>d</c>: el Centro del documento no está dado de baja y algún
        /// contrato de acceso del Tenant TCE en ese Centro tiene hoy la lectura efectiva de ese Tenant TEC. Necesita <c>v_tec</c>
        /// y <c>v_hoy</c>.
        /// <para>
        /// La baja del Centro cierra las tres vías (listado, descarga y acuse) aunque el contrato y la Participación sigan
        /// vigentes: decisión restrictiva de la coordinadora (revisión Codex de la #430), revisable por Chris; no amplía nada.
        /// </para>
        /// </summary>
        public const string AlcanceDelTenantTec =
            """
            EXISTS (SELECT 1 FROM public."Centros" cb
                                WHERE cb."TenantId" = d."TenantId" AND cb."Id" = d."CentroId" AND NOT cb."EstaEliminado")
                       AND EXISTS (SELECT 1 FROM public."ContratosAcceso" c
                                WHERE c."TenantId" = d."TenantId" AND c."CentroId" = d."CentroId"
                                  AND c."TenantId" <> v_tec
                                  AND public.app_inbound_tenant_contratista_del_contrato(c."TenantId", c."Id", v_hoy) = v_tec)
            """;

        private const string Guardias =
            """
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
            """;

        public static readonly string FuncionesTec =
            $$"""
            CREATE FUNCTION public.app_inbound_tec_informacion_centro()
                RETURNS TABLE("DocumentoId" uuid, "VersionId" uuid, "TenantPropietarioId" uuid, "CentroId" uuid, "Centro" text,
                              "Nombre" text, "Tipo" text, "Modalidad" text, "Numero" integer, "PublicadaEnUtc" timestamp with time zone,
                              "PlazoAcuseHasta" date, "HuellaSha256" text, "AcusadoEnUtc" timestamp with time zone,
                              "FirmanteNombre" text, "FirmanteCargo" text)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_hoy date;
            BEGIN
            {{Guardias}}
                RETURN QUERY
                    SELECT d."Id", v."Id", d."TenantId", d."CentroId", ce."Nombre"::text,
                           d."Nombre"::text, d."Tipo"::text, d."Modalidad"::text, v."Numero", v."PublicadaEnUtc",
                           v."PlazoAcuseHasta", v."HuellaSha256"::text, a."AcusadoEnUtc",
                           a."FirmanteNombre"::text, a."FirmanteCargo"::text
                      FROM public."DocumentosInformacionCentro" d
                      JOIN public."VersionesInformacionCentro" v
                        ON v."TenantId" = d."TenantId" AND v."DocumentoId" = d."Id" AND v."Estado" = 'Publicada'
                      JOIN public."Centros" ce ON ce."TenantId" = d."TenantId" AND ce."Id" = d."CentroId"
                      LEFT JOIN public."AcusesInformacionCentro" a
                        ON a."TenantId" = v."TenantId" AND a."VersionId" = v."Id" AND a."TenantContratistaId" = v_tec
                     WHERE NOT d."EstaEliminado"
                       AND d."TenantId" <> v_tec
                       AND {{AlcanceDelTenantTec}}
                     ORDER BY d."TenantId", ce."Nombre", d."Nombre", d."Id";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_informacion_centro() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            CREATE FUNCTION public.app_inbound_tec_archivo_informacion_centro(p_version uuid)
                RETURNS TABLE("TenantPropietarioId" uuid, "ArchivoUrl" text, "NombreArchivo" text, "HuellaSha256" text)
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_tec uuid;
                v_hoy date;
            BEGIN
            {{Guardias}}
                RETURN QUERY
                    SELECT v."TenantId", v."ArchivoUrl"::text, v."NombreArchivo"::text, v."HuellaSha256"::text
                      FROM public."VersionesInformacionCentro" v
                      JOIN public."DocumentosInformacionCentro" d ON d."TenantId" = v."TenantId" AND d."Id" = v."DocumentoId"
                     WHERE v."Id" = p_version
                       AND v."Estado" = 'Publicada'
                       AND NOT d."EstaEliminado"
                       AND d."TenantId" <> v_tec
                       AND {{AlcanceDelTenantTec}};
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_archivo_informacion_centro(uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            CREATE FUNCTION public.app_inbound_tec_acusar_informacion_centro(p_version uuid, p_firmante_nombre text, p_firmante_cargo text)
                RETURNS uuid
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tec uuid;
                v_hoy date;
                v_tce uuid;
                v_modalidad text;
                v_huella text;
                v_nombre text := NULLIF(pg_catalog.btrim(p_firmante_nombre), '');
                v_cargo text := NULLIF(pg_catalog.btrim(p_firmante_cargo), '');
                v_id uuid;
            BEGIN
            {{Guardias}}
                SELECT v."TenantId", d."Modalidad", v."HuellaSha256"
                  INTO v_tce, v_modalidad, v_huella
                  FROM public."VersionesInformacionCentro" v
                  JOIN public."DocumentosInformacionCentro" d ON d."TenantId" = v."TenantId" AND d."Id" = v."DocumentoId"
                 WHERE v."Id" = p_version
                   AND v."Estado" = 'Publicada'
                   AND NOT d."EstaEliminado"
                   AND d."TenantId" <> v_tec
                   AND {{AlcanceDelTenantTec}}
                   FOR SHARE OF v;
                IF v_tce IS NULL THEN
                    RAISE EXCEPTION 'La versión no existe, ya no es la vigente o no está al alcance de la Empresa contratista.' USING ERRCODE = 'P0002';
                END IF;

                IF v_modalidad = 'Firmado' THEN
                    IF v_nombre IS NULL OR v_cargo IS NULL THEN
                        RAISE EXCEPTION 'La firma exige el nombre y el cargo de quien firma.' USING ERRCODE = '22023';
                    END IF;
                    IF pg_catalog.length(v_nombre) > {{LongitudMaximaFirmante}}
                       OR pg_catalog.length(v_cargo) > {{LongitudMaximaFirmante}} THEN
                        RAISE EXCEPTION 'El nombre y el cargo no pueden pasar de {{LongitudMaximaFirmante}} caracteres.' USING ERRCODE = '22001';
                    END IF;
                ELSE
                    v_nombre := NULL;
                    v_cargo := NULL;
                END IF;

                INSERT INTO public."AcusesInformacionCentro"
                    ("Id", "TenantId", "VersionId", "TenantContratistaId", "UsuarioId", "TenantOrigenId", "Modalidad",
                     "FirmanteNombre", "FirmanteCargo", "HuellaSha256", "AcusadoEnUtc")
                VALUES (public.app_inbound_nuevo_id(), v_tce, p_version, v_tec, public.app_ctx_usuario_id(),
                        NULLIF(public.app_ctx_tenant_origen_id(), v_tec), v_modalidad,
                        v_nombre, v_cargo, v_huella, pg_catalog.now())
                ON CONFLICT ("TenantId", "VersionId", "TenantContratistaId") DO NOTHING
                RETURNING "Id" INTO v_id;

                IF v_id IS NULL THEN
                    SELECT a."Id" INTO v_id
                      FROM public."AcusesInformacionCentro" a
                     WHERE a."TenantId" = v_tce AND a."VersionId" = p_version AND a."TenantContratistaId" = v_tec;
                END IF;
                RETURN v_id;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_acusar_informacion_centro(uuid, text, text) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            """.ReplaceLineEndings("\n");

        public const string QuitaFuncionesTec =
            """
            DROP FUNCTION public.app_inbound_tec_acusar_informacion_centro(uuid, text, text);
            DROP FUNCTION public.app_inbound_tec_archivo_informacion_centro(uuid);
            DROP FUNCTION public.app_inbound_tec_informacion_centro();
            """;
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DocumentosInformacionCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CentroId = table.Column<Guid>(type: "uuid", nullable: false),
                    Nombre = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Tipo = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Modalidad = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CreadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    CreadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EstaEliminado = table.Column<bool>(type: "boolean", nullable: false),
                    EliminadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EliminadoPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentosInformacionCentro", x => x.Id);
                    table.UniqueConstraint("AK_DocumentosInformacionCentro_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_DocumentosInformacionCentro_Modalidad", "\"Modalidad\" IN ('Firmado', 'Leido')");
                    table.CheckConstraint("CK_DocumentosInformacionCentro_Tipo", "\"Tipo\" IN ('InformacionRiesgos', 'MedidasEmergencia', 'InstruccionesTitular')");
                    table.ForeignKey(
                        name: "FK_DocumentosInformacionCentro_Centros_TenantId_CentroId",
                        columns: x => new { x.TenantId, x.CentroId },
                        principalTable: "Centros",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VersionesInformacionCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Numero = table.Column<int>(type: "integer", nullable: false),
                    Estado = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ArchivoUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    NombreArchivo = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    HuellaSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Cambio = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    PublicadaPorUsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublicadaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PlazoAcuseHasta = table.Column<DateOnly>(type: "date", nullable: false),
                    SustituidaEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VersionesInformacionCentro", x => x.Id);
                    table.UniqueConstraint("AK_VersionesInformacionCentro_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_VersionesInformacionCentro_ArchivoDelTenant", "starts_with(\"ArchivoUrl\", replace(\"TenantId\"::text, '-', '') || '/') AND length(\"ArchivoUrl\") > 33 AND strpos(substr(\"ArchivoUrl\", 34), '/') = 0 AND strpos(\"ArchivoUrl\", '..') = 0");
                    table.CheckConstraint("CK_VersionesInformacionCentro_Estado", "\"Estado\" IN ('Publicada', 'Sustituida')");
                    table.CheckConstraint("CK_VersionesInformacionCentro_Huella", "\"HuellaSha256\" ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("CK_VersionesInformacionCentro_Numero", "\"Numero\" >= 1");
                    table.CheckConstraint("CK_VersionesInformacionCentro_SustituidaSegunEstado", "(\"Estado\" = 'Sustituida') = (\"SustituidaEnUtc\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_VersionesInformacionCentro_DocumentosInformacionCentro_Tena~",
                        columns: x => new { x.TenantId, x.DocumentoId },
                        principalTable: "DocumentosInformacionCentro",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AcusesInformacionCentro",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantContratistaId = table.Column<Guid>(type: "uuid", nullable: false),
                    UsuarioId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantOrigenId = table.Column<Guid>(type: "uuid", nullable: true),
                    Modalidad = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    FirmanteNombre = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    FirmanteCargo = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    HuellaSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AcusadoEnUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AcusesInformacionCentro", x => x.Id);
                    table.CheckConstraint("CK_AcusesInformacionCentro_FirmanteSegunModalidad", "(\"Modalidad\" = 'Firmado' AND \"FirmanteNombre\" IS NOT NULL AND \"FirmanteCargo\" IS NOT NULL) OR (\"Modalidad\" = 'Leido' AND \"FirmanteNombre\" IS NULL AND \"FirmanteCargo\" IS NULL)");
                    table.CheckConstraint("CK_AcusesInformacionCentro_Huella", "\"HuellaSha256\" ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("CK_AcusesInformacionCentro_Modalidad", "\"Modalidad\" IN ('Firmado', 'Leido')");
                    table.CheckConstraint("CK_AcusesInformacionCentro_OtroTenant", "\"TenantContratistaId\" <> \"TenantId\"");
                    table.ForeignKey(
                        name: "FK_AcusesInformacionCentro_VersionesInformacionCentro_TenantId~",
                        columns: x => new { x.TenantId, x.VersionId },
                        principalTable: "VersionesInformacionCentro",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AcusesInformacionCentro_TenantId_VersionId_TenantContratist~",
                table: "AcusesInformacionCentro",
                columns: new[] { "TenantId", "VersionId", "TenantContratistaId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentosInformacionCentro_TenantId_CentroId",
                table: "DocumentosInformacionCentro",
                columns: new[] { "TenantId", "CentroId" });

            migrationBuilder.CreateIndex(
                name: "IX_VersionesInformacionCentro_TenantId_DocumentoId_Numero",
                table: "VersionesInformacionCentro",
                columns: new[] { "TenantId", "DocumentoId", "Numero" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VersionesInformacionCentro_UnaPublicadaPorDocumento",
                table: "VersionesInformacionCentro",
                columns: new[] { "TenantId", "DocumentoId" },
                unique: true,
                filter: "\"Estado\" = 'Publicada'");

            migrationBuilder.Sql(PrivilegiosYRls);
            migrationBuilder.Sql(SustitucionIrreversible);
            migrationBuilder.Sql(FuncionesTec);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(QuitaFuncionesTec);

            migrationBuilder.DropTable(
                name: "AcusesInformacionCentro");

            migrationBuilder.DropTable(
                name: "VersionesInformacionCentro");

            // El trigger cae con su tabla; la función, después.
            migrationBuilder.Sql("DROP FUNCTION public.version_informacion_centro_sustitucion_irreversible();");

            migrationBuilder.DropTable(
                name: "DocumentosInformacionCentro");
        }
    }
}
