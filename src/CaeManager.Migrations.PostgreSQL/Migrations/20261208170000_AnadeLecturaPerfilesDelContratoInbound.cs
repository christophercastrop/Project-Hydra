using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-43b, PR 1 (DECISION_LOG 2026-12-08, opción A; D-3, D-6 y D-7 del 2026-12-05): el Tenant TCE lee, por un contrato de
    /// acceso suyo, el puesto, las Actividades y los riesgos del perfil de los Trabajadores del Tenant TEC asignados a él, con la
    /// misma condición que la lectura X-1. Solo esquema y SQL: los lectores de Application que calculan requisitos son la PR 2.
    /// <para>
    /// <b>Lectura.</b> <c>app_inbound_perfiles_del_contrato(p_contrato)</c>, <c>SECURITY DEFINER</c> con el patrón de
    /// <c>app_inbound_documentos_autorizados</c>: la guardia de FalloCerradoLecturaInbound justo tras el BEGIN, la del contexto
    /// firmado (42501), el Tenant lector y el usuario del contexto y nunca de un parámetro. <b>Sin <c>EXECUTE</c> para ningún
    /// rol de aplicación en esta PR</b>, tampoco para <c>cae_app_runtime</c>: el <c>GRANT</c> a <c>cae_app_runtime</c> llega en
    /// la PR 2, en la misma PR que su lector C# con <c>ExigirFueraDeTransaccion</c> y el trinquete que lo vigila, porque el SQL
    /// no puede impedir que el rollback de una transacción del llamante borre la traza (DN-c). C1 a C3 (consentimiento, sin revocación del par, contrato aceptado y confirmación vigente) los
    /// decide <c>app_inbound_lectura_del_contrato</c>, la misma auxiliar de X-1, que se llama y no se copia; C4 (asignación
    /// vigente al contrato y a su Centro actual, Confirmada, y Trabajador no eliminado ni anonimizado) la auxiliar nueva
    /// <c>app_inbound_trabajadores_del_contrato</c>, con el texto del bloque de Trabajador de
    /// <c>app_inbound_documentos_del_contrato</c> (lo vigila <c>LecturaPerfilesDelContratoEsquemaTests</c>); y la auxiliar
    /// <c>app_inbound_trabajadores_con_perfil_del_contrato</c> exige además el perfil en el Tenant propietario, el predicado que
    /// comparten lectura y señal. Solo en READ COMMITTED (25000 si no, como el cotejo de CIF); el lector de la PR 2 tiene
    /// además que rechazar toda transacción del llamante, como <c>LectorDocumentosInboundEnBase</c>. Devuelve solo
    /// <c>TrabajadorId</c>, <c>CodigoPuesto</c>, <c>CodigosActividades</c> y <c>CodigosRiesgos</c>: nunca el convenio (D-7) ni la
    /// <c>Version</c>. Sin consentimiento no devuelve nada (D-6), sin decir el motivo, como la lectura de Documentos.
    /// </para>
    /// <para>
    /// <b>Traza (DN-c).</b> En <c>AccesosLecturaInbound</c>, del Tenant TEC, con el tipo nuevo <c>Perfiles</c> y sin Documento,
    /// igual que el <c>Listado</c>: una fila por llamada que da lectura, insertada en la misma sentencia que vuelve a comprobar
    /// C1 a C3 (CTE), así que sin lectura no queda traza y una revocación entre la comprobación previa y la lectura la corta
    /// entera. La ampara el consentimiento. Como el <c>Listado</c>, no enumera los Trabajadores leídos.
    /// </para>
    /// <para>
    /// <b>Señal.</b> <c>app_inbound_senalar</c> admite <c>PerfilTrabajadorCambiado</c> con el id del Trabajador, y avisa solo a
    /// los Tenants TCE que leerían ese perfil por el contrato (las mismas auxiliares: sin perfil declarado no hay señal). Solo
    /// para ese tipo, la señal se niega (25000) fuera de READ COMMITTED, como la lectura: con la instantánea de la transacción
    /// avisaría a un Tenant TCE cuyo par se revocó antes de la sentencia. Misma firma, retorno, propietario y privilegios
    /// (<c>CREATE OR REPLACE</c>); <c>DocumentoSubido</c> no cambia, tampoco en su aislamiento. El emisor (el Command que guarda el perfil) es
    /// la PR 2.
    /// </para>
    /// <para>
    /// <b>Fuera de esta PR.</b> La plantilla «por puesto» (DN-a) y la extensión de <c>app_inbound_tec_requerimientos</c>: esa
    /// función devuelve requisitos por contrato, y su lector C# los reparte a todos los Trabajadores asignados; una fila de
    /// perfil sin ese cambio del lector se pediría a todos. Van con la PR 2.
    /// </para>
    /// <para>
    /// <b>Ampliación (auditoría, MEDIA).</b> <c>app_inbound_tec_requerimientos()</c> deja de devolver en «No aplica» el id de un
    /// Trabajador anonimizado o dado de baja (<see cref="RequerimientosTecSinTrabajadoresRetirados"/>); sin cambio visible.
    /// </para>
    /// <para>
    /// <b>Ranura anterior.</b> No llama a la función nueva y no emite el tipo nuevo; el CHECK ampliado la admite. <b>Down</b>
    /// restaura la señal anterior, borra las tres funciones y vuelve a los CHECK anteriores, que fallan si ya hay una traza
    /// <c>Perfiles</c> o una señal <c>PerfilTrabajadorCambiado</c>: no borra trazas ni avisos.
    /// </para>
    /// </summary>
    public partial class AnadeLecturaPerfilesDelContratoInbound : Migration
    {
        // C4 para un Trabajador: el bloque de Trabajador de app_inbound_documentos_del_contrato (AnadeEstadoConfirmacionAsignaciones),
        // sin el Documento. Auxiliar sin SECURITY DEFINER y sin EXECUTE para nadie salvo el propietario, como las de B-09a2: solo
        // la llaman funciones públicas que ya corren como él. Una asignación inventada no da nada: exige el Tenant TCE que lee,
        // el contrato que se lee y el Centro que el contrato tiene hoy.
        public static readonly string TrabajadoresDelContrato =
            """
            CREATE FUNCTION public.app_inbound_trabajadores_del_contrato(p_tenant uuid, p_lector uuid, p_contrato uuid, p_centro uuid)
                RETURNS SETOF uuid
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT a."TrabajadorId"
                FROM public."AsignacionesTrabajadorContratoAcceso" a
                JOIN public."Trabajadores" t ON t."TenantId" = a."TenantId" AND t."Id" = a."TrabajadorId"
               WHERE a."TenantId" = p_tenant AND a."TenantTceId" = p_lector
                 AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = p_centro
                 AND a."RetiradaEnUtc" IS NULL
                 AND a."Estado" = 'Confirmada'
                 AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_trabajadores_del_contrato(uuid, uuid, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            """.ReplaceLineEndings("\n");

        // Los Trabajadores cuyo perfil se lee por el contrato: C4 y, además, un perfil declarado en el Tenant propietario (el
        // Tenant TEC). Es el único predicado que comparten la lectura y la señal PerfilTrabajadorCambiado, para que la señal nunca
        // avise a un Tenant TCE cuya lectura no devolvería el perfil de ese Trabajador. Mismo régimen que la auxiliar de C4.
        public static readonly string TrabajadoresConPerfilDelContrato =
            """
            CREATE FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(p_tenant uuid, p_lector uuid, p_contrato uuid, p_centro uuid)
                RETURNS SETOF uuid
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT p."TrabajadorId"
                FROM public."PerfilesTrabajador" p
               WHERE p."TenantId" = p_tenant
                 AND p."TrabajadorId" IN (SELECT x FROM public.app_inbound_trabajadores_del_contrato(p_tenant, p_lector, p_contrato, p_centro) x);
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            """.ReplaceLineEndings("\n");

        // La comprobación previa (v_lec) solo sirve para salir pronto: en READ COMMITTED cada sentencia toma su instantánea, así
        // que quien decide es la llamada a app_inbound_lectura_del_contrato dentro de la sentencia que lee y traza, con el mismo
        // Tenant TEC, consentimiento y Centro (patrón de app_inbound_documentos_autorizados). Por eso, como el cotejo de CIF
        // (AnadeCotejoCifInbound), la función se niega (25000) fuera de READ COMMITTED: en REPEATABLE READ o SERIALIZABLE las dos
        // comprobaciones verían la instantánea de la transacción y no una revocación confirmada después. Que la traza no la
        // deshaga el rollback de una transacción del llamante no lo garantiza el SQL: el lector de Application (PR 2) tiene que
        // rechazar toda transacción antes de llamar, como LectorDocumentosInboundEnBase.ExigirFueraDeTransaccion. Por eso esta PR
        // no concede EXECUTE a nadie (ni a cae_app_runtime): con el permiso y sin ese lector, cualquier código del runtime podría
        // llamarla dentro de una transacción y deshacer la traza de una lectura ya entregada. El GRANT EXECUTE ... TO
        // cae_app_runtime va en la PR 2, en la misma PR que el lector con ExigirFueraDeTransaccion y su trinquete.
        public static readonly string PerfilesDelContrato =
            """
            CREATE FUNCTION public.app_inbound_perfiles_del_contrato(p_contrato uuid)
                RETURNS TABLE("TrabajadorId" uuid, "CodigoPuesto" text, "CodigosActividades" text[], "CodigosRiesgos" text[])
                LANGUAGE plpgsql SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            #variable_conflict use_column
            DECLARE
                v_lector uuid;
                v_usuario uuid;
                v_hoy date;
                v_lec record;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la lectura Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se lee nada de otro Tenant.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La lectura de perfiles Inbound solo se ejecuta en READ COMMITTED: con otra instantánea no vería una revocación ya confirmada.' USING ERRCODE = '25000';
                END IF;
                v_lector := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                SELECT * INTO v_lec FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy);
                IF NOT FOUND THEN
                    RETURN;
                END IF;
                RETURN QUERY
                    WITH lec AS MATERIALIZED (
                        SELECT 1 AS ok
                          FROM public.app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy) l
                         WHERE l.tenant_contratista = v_lec.tenant_contratista
                           AND l.consentimiento_id = v_lec.consentimiento_id
                           AND l.centro_id = v_lec.centro_id),
                    traza AS (
                        INSERT INTO public."AccesosLecturaInbound" ("Id", "TenantId", "AutorizacionId", "ConsentimientoId", "ContratoAccesoId",
                                                                    "TenantLectorId", "TenantOrigenLectorId", "UsuarioId", "DocumentoId", "Tipo", "MomentoUtc")
                        SELECT public.app_inbound_nuevo_id(), v_lec.tenant_contratista, NULL::uuid, v_lec.consentimiento_id, p_contrato,
                               v_lector, NULLIF(public.app_ctx_tenant_origen_id(), v_lector), v_usuario, NULL::uuid, 'Perfiles', pg_catalog.now()
                          FROM lec)
                    SELECT p."TrabajadorId", p."CodigoPuesto"::text, p."CodigosActividades", p."CodigosRiesgos"
                      FROM public."PerfilesTrabajador" p
                     WHERE p."TenantId" = v_lec.tenant_contratista
                       AND EXISTS (SELECT 1 FROM lec)
                       AND p."TrabajadorId" IN (SELECT x FROM public.app_inbound_trabajadores_con_perfil_del_contrato(
                               v_lec.tenant_contratista, v_lector, p_contrato, v_lec.centro_id) x)
                     ORDER BY p."TrabajadorId";
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_perfiles_del_contrato(uuid) FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;

            """.ReplaceLineEndings("\n");

        // app_inbound_senalar de AnadeSenalesInbound con el tipo nuevo. La guardia del tipo sigue antes de escribir: un tipo sin
        // condición sería una señal sin X-1. Cada tipo tiene su auxiliar y no se mezclan: un id de Documento con
        // PerfilTrabajadorCambiado (o al revés) no avisa a nadie. Solo PerfilTrabajadorCambiado exige READ COMMITTED (25000), como
        // la lectura de perfiles: en REPEATABLE READ o SERIALIZABLE, app_inbound_lectura_del_contrato vería la instantánea de la
        // transacción y avisaría a un Tenant TCE cuyo par se revocó antes de la sentencia. DocumentoSubido conserva el
        // comportamiento de AnadeSenalesInbound, también en su aislamiento; cambiarlo es otra decisión, fuera de esta PR.
        public static readonly string SenalarConPerfil =
            """
            CREATE OR REPLACE FUNCTION public.app_inbound_senalar(p_tipo text, p_id uuid)
                RETURNS void
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tec uuid;
                v_hoy date;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: la señal Inbound no puede comprobar los datos del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se avisa a otro Tenant.' USING ERRCODE = '42501';
                END IF;
                IF p_tipo IS NULL OR p_tipo NOT IN ('DocumentoSubido', 'PerfilTrabajadorCambiado') OR p_id IS NULL THEN
                    RAISE EXCEPTION 'Señal Inbound no admitida: tipo %, id %.', p_tipo, p_id USING ERRCODE = '22023';
                END IF;
                IF p_tipo = 'PerfilTrabajadorCambiado' AND pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'La señal de perfil Inbound solo se emite en READ COMMITTED: con otra instantánea avisaría a quien ya no lee el perfil.' USING ERRCODE = '25000';
                END IF;
                v_tec := public.app_ctx_tenant_id();
                v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;
                INSERT INTO public."SenalesInbound" ("Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc")
                SELECT public.app_inbound_nuevo_id(), c."TenantId", v_tec, c."Id", p_tipo, p_id, pg_catalog.now()
                  FROM public."ContratosAcceso" c
                  CROSS JOIN LATERAL public.app_inbound_lectura_del_contrato(c."TenantId", c."Id", v_hoy) l
                 WHERE c."TenantContratistaId" = v_tec
                   AND c."TenantId" <> v_tec
                   AND l.tenant_contratista = v_tec
                   AND ((p_tipo = 'DocumentoSubido'
                         AND EXISTS (SELECT 1 FROM public.app_inbound_documentos_del_contrato(v_tec, c."TenantId", c."Id", l.centro_id) x
                                      WHERE x = p_id))
                        OR (p_tipo = 'PerfilTrabajadorCambiado'
                            AND EXISTS (SELECT 1 FROM public.app_inbound_trabajadores_con_perfil_del_contrato(v_tec, c."TenantId", c."Id", l.centro_id) x
                                         WHERE x = p_id)))
                ON CONFLICT ("TenantId", "ContratoAccesoId", "Tipo", "ObjetoId") WHERE "ProcesadaEnUtc" IS NULL DO NOTHING;
            END;
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_senalar(text, uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_senalar(text, uuid) TO cae_app_runtime;

            """.ReplaceLineEndings("\n");

        private const string TrabajadorDeLaExcepcion = "JOIN public.\"Trabajadores\" t ON t.\"TenantId\" = v_tec AND t.\"Id\" = e.\"SujetoId\"";

        /// <summary>
        /// Ampliación (auditoría, MEDIA): la definición vigente de <c>app_inbound_tec_requerimientos()</c>
        /// (<see cref="RetirarConFechaAjustesYActividadesContrato"/>) con un único cambio: el «No aplica» de un Trabajador solo
        /// devuelve su id si no está eliminado ni anonimizado. Hasta ahora solo lo descartaba Application
        /// (<c>ObtenerRequerimientosTecQuery</c>); es defensa en profundidad, sin cambio visible. Misma firma y privilegios.
        /// </summary>
        public static readonly string RequerimientosTecSinTrabajadoresRetirados = UnaSolaVez(
            RetirarConFechaAjustesYActividadesContrato.RedefineFuncionRequerimientosTec,
            TrabajadorDeLaExcepcion,
            TrabajadorDeLaExcepcion + " AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL");

        private static string UnaSolaVez(string texto, string anterior, string nuevo)
        {
            var primera = texto.IndexOf(anterior, System.StringComparison.Ordinal);
            if (primera < 0 || texto.IndexOf(anterior, primera + anterior.Length, System.StringComparison.Ordinal) >= 0)
                throw new System.InvalidOperationException($"Se esperaba una sola aparición de «{anterior}».");
            return texto.Remove(primera, anterior.Length).Insert(primera, nuevo);
        }

        // Down: la señal de AnadeSenalesInbound, tal cual, sobre la función que ya existe (mismos privilegios), y después se
        // borran las tres funciones nuevas, de la que llama a la que es llamada (la señal restaurada ya no llama a las auxiliares).
        public static readonly string QuitaLecturaYRestauraSenal =
            AnadeSenalesInbound.FuncionSenalar.Replace(
                "CREATE FUNCTION public.app_inbound_senalar(", "CREATE OR REPLACE FUNCTION public.app_inbound_senalar(", System.StringComparison.Ordinal)
            + "\n" +
            """
            DROP FUNCTION public.app_inbound_perfiles_del_contrato(uuid);
            DROP FUNCTION public.app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid);
            DROP FUNCTION public.app_inbound_trabajadores_del_contrato(uuid, uuid, uuid, uuid);
            """.ReplaceLineEndings("\n");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_SenalesInbound_Tipo",
                table: "SenalesInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SenalesInbound_Tipo",
                table: "SenalesInbound",
                sql: "\"Tipo\" IN ('DocumentoSubido', 'PerfilTrabajadorCambiado')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound",
                sql: "(\"Tipo\" IN ('Listado', 'Perfiles') AND \"DocumentoId\" IS NULL) OR (\"Tipo\" = 'Apertura' AND \"DocumentoId\" IS NOT NULL)");

            migrationBuilder.Sql(TrabajadoresDelContrato + TrabajadoresConPerfilDelContrato + PerfilesDelContrato + SenalarConPerfil);
            migrationBuilder.Sql(RequerimientosTecSinTrabajadoresRetirados);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RetirarConFechaAjustesYActividadesContrato.RedefineFuncionRequerimientosTec);
            migrationBuilder.Sql(QuitaLecturaYRestauraSenal);

            // Los CHECK anteriores se validan contra todas las filas, sin RLS: con una traza Perfiles o una señal
            // PerfilTrabajadorCambiado el Down falla aquí y la transacción de la migración lo deshace todo.
            migrationBuilder.DropCheckConstraint(
                name: "CK_SenalesInbound_Tipo",
                table: "SenalesInbound");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SenalesInbound_Tipo",
                table: "SenalesInbound",
                sql: "\"Tipo\" IN ('DocumentoSubido')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AccesosLecturaInbound_DocumentoSegunTipo",
                table: "AccesosLecturaInbound",
                sql: "(\"Tipo\" = 'Listado' AND \"DocumentoId\" IS NULL) OR (\"Tipo\" = 'Apertura' AND \"DocumentoId\" IS NOT NULL)");
        }
    }
}
