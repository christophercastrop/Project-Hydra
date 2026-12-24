using System;

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// SQL del alta y la corrección de Trabajadores del Tenant TEC por el Tenant TCE (Chris, 2026-12-24, R1 a R5). No es una
    /// migración: la usa la que lo aplica.
    /// <para>
    /// El Trabajador sigue siendo del Tenant TEC. La RLS no cambia: escriben dos funciones <c>SECURITY DEFINER</c>, que sacan el
    /// Tenant TCE del contexto firmado y exigen un contrato de acceso <c>Activo</c> con la lectura vigente (C1 a C3),
    /// Participación <c>Activa</c> y una relación demostrable con el Trabajador. La base no conoce la capacidad, el ámbito
    /// efectivo, la impersonación ni el interruptor de la escritura: los comprueba la aplicación.
    /// </para>
    /// <para>
    /// Orden de bloqueo: <c>inbound.asignacion</c>, contratos, <c>inbound.vigencia_asignacion</c>, consentimiento,
    /// asignaciones, Trabajador y Participaciones, cada grupo por Id. El Trabajador se toma siempre <c>FOR NO KEY UPDATE</c>,
    /// también al solo asignar: así el bloqueo no sube a mitad de la transacción. Los dos candados del límite de intentos son los últimos. Un 40P01
    /// deshace la transacción entera y lo repite <c>ITransaccionDeComando</c>.
    /// </para>
    /// <para>
    /// El registro va en la misma transacción. El del Tenant TEC no lleva usuario, porque <c>cuentas_lectura</c> le abriría la
    /// cuenta de quien escribe; el del Tenant TCE lleva la persona y ningún dato del Trabajador.
    /// </para>
    /// </summary>
    public static class EscrituraTrabajadoresPorTce
    {
        public const int LimitePorUsuarioHora = 10;
        public const int LimitePorTenantDia = 50;

        /// <summary>Acciones del registro. Iguales a las de <c>RegistroAuditoria</c>, con 20 caracteres como máximo.</summary>
        public const string AccionAlta = "AltaPorCliente";
        public const string AccionCorreccion = "CorreccionPorCliente";
        public const string AccionNoGuardado = "TrabajadorNoGuardado";

        private const string SinUsuario = "00000000-0000-0000-0000-000000000000";

        /// <summary>Las guardas comunes de las dos funciones de escritura, justo tras el BEGIN.</summary>
        private const string Guardas =
            """
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                                WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: el Tenant TCE no puede escribir el Trabajador del Tenant propietario', current_user;
                END IF;
                IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN
                    RAISE EXCEPTION 'Sin contexto firmado con Tenant y usuario: no se escribe ningún Trabajador.' USING ERRCODE = '42501';
                END IF;
                v_tce := public.app_ctx_tenant_id();
                v_usuario := public.app_ctx_usuario_id();
                IF NOT EXISTS (SELECT 1 FROM public."ProductosContratados" pc
                                WHERE pc."TenantId" = v_tce AND pc."Linea" = 'Inbound'
                                  AND pc."Estado" = 'Vigente' AND NOT pc."EstaEliminado"
                                  AND pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp()) THEN
                    RAISE EXCEPTION 'El Tenant del contexto no tiene la línea Inbound vigente: no escribe Trabajadores.' USING ERRCODE = '42501';
                END IF;
                IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                    RAISE EXCEPTION 'Escribir un Trabajador solo se ejecuta en READ COMMITTED: con otra instantánea no vería una retirada ya confirmada.' USING ERRCODE = '25000';
                END IF;
                -- La vía solo describe la fila del Tenant TCE, no autoriza. Normal es quien viene del propio Tenant; las otras dos vienen de otro y nombran lo que las ampara.
                IF p_via IS NULL OR p_via NOT IN ('Normal', 'OperacionDelegada', 'EncargoAdministracion')
                   OR (p_via = 'Normal' AND (public.app_ctx_tenant_origen_id() IS DISTINCT FROM v_tce OR p_via_id IS NOT NULL))
                   OR (p_via <> 'Normal' AND (p_via_id IS NULL OR COALESCE(public.app_ctx_tenant_origen_id(), v_tce) = v_tce)) THEN
                    RAISE EXCEPTION 'La vía de acceso no corresponde al contexto firmado.' USING ERRCODE = '22023';
                END IF;
                IF p_contrato IS NULL OR p_nombre IS NULL OR p_apellidos IS NULL OR p_dni IS NULL
                   OR p_destinos IS NULL OR p_asignaciones IS NULL
                   OR pg_catalog.array_position(p_destinos, NULL) IS NOT NULL
                   OR pg_catalog.array_position(p_asignaciones, NULL) IS NOT NULL THEN
                    RAISE EXCEPTION 'Faltan datos del Trabajador o de sus contratos.' USING ERRCODE = '22004';
                END IF;
                IF pg_catalog.cardinality(p_destinos) <> pg_catalog.cardinality(p_asignaciones)
                   OR pg_catalog.cardinality(p_destinos) > 100
                   OR pg_catalog.cardinality(p_destinos) <> (SELECT pg_catalog.count(DISTINCT d) FROM pg_catalog.unnest(p_destinos) d)
                   OR pg_catalog.btrim(p_nombre) = '' OR pg_catalog.length(p_nombre) > 100
                   OR pg_catalog.btrim(p_apellidos) = '' OR pg_catalog.length(p_apellidos) > 150
                   OR pg_catalog.length(p_puesto) > 150
                   OR p_dni !~ '^[0-9A-Z]{5,20}$' OR p_dni !~ '[0-9]' THEN
                    RAISE EXCEPTION 'Los datos del Trabajador o de sus contratos no son válidos.' USING ERRCODE = '22023';
                END IF;

            """;

        /// <summary>
        /// Funciones internas, sin EXECUTE para ningún rol de la aplicación y sin <c>SECURITY DEFINER</c>: solo las llaman las
        /// públicas de esta clase, que ya corren como el propietario.
        /// </summary>
        private const string Internas =
            """
            -- Bloquea todo en orden y devuelve el Tenant TEC, o NULL si algún contrato no admite escritura.
            CREATE FUNCTION public.app_inbound_tce_bloquear_para_escribir(p_tce uuid, p_contrato uuid, p_destinos uuid[], p_trabajador uuid)
                RETURNS uuid
                LANGUAGE plpgsql VOLATILE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_todos uuid[];
                v_uno uuid;
                v_tec uuid;
                v_otro uuid;
                v_hoy date;
            BEGIN
                SELECT pg_catalog.array_agg(DISTINCT d ORDER BY d) INTO v_todos
                  FROM pg_catalog.unnest(pg_catalog.array_append(p_destinos, p_contrato)) d;
                FOR v_uno IN SELECT d FROM pg_catalog.unnest(p_destinos) d ORDER BY d LOOP
                    -- Solo contratos propios: el candado de otro Tenant no se toca.
                    IF NOT EXISTS (SELECT 1 FROM public."ContratosAcceso" c WHERE c."Id" = v_uno AND c."TenantId" = p_tce) THEN
                        RETURN NULL;
                    END IF;
                    PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('inbound.asignacion:' || v_uno::text, 0));
                END LOOP;
                FOREACH v_uno IN ARRAY v_todos LOOP
                    IF v_uno = ANY (p_destinos) THEN
                        SELECT c."TenantContratistaId" INTO v_otro FROM public."ContratosAcceso" c
                         WHERE c."Id" = v_uno AND c."TenantId" = p_tce AND NOT c."EstaEliminado"
                           FOR NO KEY UPDATE;
                    ELSE
                        SELECT c."TenantContratistaId" INTO v_otro FROM public."ContratosAcceso" c
                         WHERE c."Id" = v_uno AND c."TenantId" = p_tce AND NOT c."EstaEliminado"
                           FOR SHARE;
                    END IF;
                    IF NOT FOUND OR v_otro IS NULL OR v_otro = p_tce OR v_otro <> COALESCE(v_tec, v_otro) THEN
                        RETURN NULL;
                    END IF;
                    v_tec := v_otro;
                END LOOP;
                FOREACH v_uno IN ARRAY v_todos LOOP
                    IF v_uno = ANY (p_destinos) THEN
                        PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('inbound.vigencia_asignacion:' || v_uno::text || ':' || p_trabajador::text, 0));
                    ELSE
                        PERFORM pg_catalog.pg_advisory_xact_lock_shared(pg_catalog.hashtextextended('inbound.vigencia_asignacion:' || v_uno::text || ':' || p_trabajador::text, 0));
                    END IF;
                END LOOP;
                PERFORM 1 FROM public."ConsentimientosLecturaDocumental" co
                  WHERE co."TenantId" = v_tec AND co."RevocadoEnUtc" IS NULL
                  ORDER BY co."Id" FOR SHARE;
                PERFORM 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                  WHERE a."TenantId" = v_tec AND a."TenantTceId" = p_tce AND a."TrabajadorId" = p_trabajador
                    AND a."ContratoAccesoId" = ANY (v_todos)
                  ORDER BY a."ContratoAccesoId", a."Id" FOR UPDATE;
                PERFORM 1 FROM public."Trabajadores" t
                  WHERE t."TenantId" = v_tec AND t."Id" = p_trabajador FOR NO KEY UPDATE;
                PERFORM 1 FROM public."ParticipacionesContratoAcceso" pa
                  WHERE pa."TenantId" = p_tce AND pa."ContratoAccesoId" = ANY (v_todos) AND pa."TenantContratistaId" = v_tec
                  ORDER BY pa."ContratoAccesoId", pa."Id" FOR SHARE;

                -- Con todo bloqueado, y no antes: cada contrato admite escritura.
                v_hoy := (pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date;
                FOREACH v_uno IN ARRAY v_todos LOOP
                    IF NOT public.app_inbound_tce_contrato_admite_escritura(p_tce, v_tec, v_uno, v_hoy) THEN
                        RETURN NULL;
                    END IF;
                END LOOP;
                RETURN v_tec;
            END;
            $$;

            -- La lectura admite un contrato Finalizado y una Participación retirada con fecha futura; la escritura, no.
            CREATE FUNCTION public.app_inbound_tce_contrato_admite_escritura(p_tce uuid, p_tec uuid, p_contrato uuid, p_hoy date)
                RETURNS boolean
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT EXISTS (
                SELECT 1
                  FROM public.app_inbound_lectura_del_contrato(p_tce, p_contrato, p_hoy) l
                  JOIN public."ContratosAcceso" c ON c."TenantId" = p_tce AND c."Id" = p_contrato
                 WHERE l.tenant_contratista = p_tec
                   AND NOT c."EstaEliminado" AND c."Estado" = 'Activo' AND c."FechaCierreReal" IS NULL
                   AND EXISTS (SELECT 1 FROM public."ParticipacionesContratoAcceso" pa
                                WHERE pa."TenantId" = p_tce AND pa."ContratoAccesoId" = p_contrato
                                  AND pa."TenantContratistaId" = p_tec
                                  AND NOT pa."EstaEliminado" AND pa."Estado" = 'Activa' AND pa."FechaAlta" <= p_hoy));
            $$;

            -- La única Empresa propia viva del Tenant TEC; NULL con cero o más de una.
            CREATE FUNCTION public.app_inbound_empresa_propia_unica(p_tec uuid)
                RETURNS uuid
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT CASE WHEN pg_catalog.count(*) = 1 THEN (pg_catalog.array_agg(e."Id"))[1] END
                FROM public."Empresas" e
               WHERE e."TenantId" = p_tec AND e."EsPropia" AND NOT e."EstaEliminado";
            $$;

            -- La relación demostrable por ese contrato: Confirmada, Pendiente, Alta o NULL (R2 y R3). El alta propia solo cuenta
            -- mientras el Trabajador no haya tenido ninguna asignación, en ningún estado, a ningún contrato del Tenant TCE.
            CREATE FUNCTION public.app_inbound_tce_relacion_trabajador(p_tce uuid, p_tec uuid, p_contrato uuid, p_trabajador uuid)
                RETURNS text
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT CASE
                WHEN NOT EXISTS (SELECT 1 FROM public."Trabajadores" t
                                  WHERE t."TenantId" = p_tec AND t."Id" = p_trabajador
                                    AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                                    AND t."EmpresaId" = public.app_inbound_empresa_propia_unica(p_tec)) THEN NULL
                ELSE COALESCE(
                  (SELECT CASE a."Estado" WHEN 'Confirmada' THEN 'Confirmada' ELSE 'Pendiente' END
                     FROM public."AsignacionesTrabajadorContratoAcceso" a
                     JOIN public."ContratosAcceso" c ON c."TenantId" = p_tce AND c."Id" = a."ContratoAccesoId" AND c."CentroId" = a."CentroId"
                    WHERE a."TenantId" = p_tec AND a."TenantTceId" = p_tce AND a."ContratoAccesoId" = p_contrato
                      AND a."TrabajadorId" = p_trabajador AND a."RetiradaEnUtc" IS NULL
                      AND a."Estado" IN ('Confirmada', 'PendienteDeConfirmar')
                    ORDER BY a."Estado" LIMIT 1),
                  (SELECT 'Alta'
                     FROM public."AltasTrabajadorPorTce" al
                    WHERE al."TenantId" = p_tec AND al."TenantTceId" = p_tce AND al."ContratoAccesoId" = p_contrato
                      AND al."TrabajadorId" = p_trabajador
                      AND NOT EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" x
                                       WHERE x."TenantId" = p_tec AND x."TenantTceId" = p_tce AND x."TrabajadorId" = p_trabajador)))
              END;
            $$;

            -- R3 y R4: lo que la Empresa contratista retiró de un contrato solo lo repone ella. Cierto si algún destino está así.
            CREATE FUNCTION public.app_inbound_tce_destino_retirado(p_tce uuid, p_tec uuid, p_trabajador uuid, p_destinos uuid[])
                RETURNS boolean
                LANGUAGE sql STABLE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              SELECT EXISTS (
                SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                 WHERE a."TenantId" = p_tec AND a."TenantTceId" = p_tce AND a."TrabajadorId" = p_trabajador
                   AND a."ContratoAccesoId" = ANY (p_destinos) AND a."RetiradaEnUtc" IS NOT NULL
                   AND NOT EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" v
                                    WHERE v."TenantId" = p_tec AND v."ContratoAccesoId" = a."ContratoAccesoId" AND v."TrabajadorId" = p_trabajador
                                      AND v."RetiradaEnUtc" IS NULL AND v."Estado" <> 'Rechazada'));
            $$;

            -- Asigna y confirma cada destino; quien llama ya descartó los retirados. motivo NULL si todo quedó asignado; si no, quien llama deshace. El límite de
            -- Trabajadores no se copia: lo aplica app_inbound_tce_decidir_asignacion.
            CREATE FUNCTION public.app_inbound_tce_asignar_destinos(p_tce uuid, p_tec uuid, p_trabajador uuid, p_destinos uuid[], p_asignaciones uuid[],
                    OUT motivo text, OUT pendientes uuid[], OUT nuevas uuid[])
                LANGUAGE plpgsql VOLATILE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_destino record;
                v_estado text;
                v_centro uuid;
                v_respuesta text;
            BEGIN
                pendientes := '{}';
                nuevas := '{}';
                FOR v_destino IN SELECT u.contrato, u.asignacion
                                   FROM ROWS FROM (pg_catalog.unnest(p_destinos), pg_catalog.unnest(p_asignaciones)) AS u(contrato, asignacion)
                                  ORDER BY u.contrato LOOP
                    SELECT a."Estado"::text INTO v_estado
                      FROM public."AsignacionesTrabajadorContratoAcceso" a
                     WHERE a."TenantId" = p_tec AND a."TenantTceId" = p_tce AND a."ContratoAccesoId" = v_destino.contrato
                       AND a."TrabajadorId" = p_trabajador AND a."RetiradaEnUtc" IS NULL AND a."Estado" <> 'Rechazada';
                    IF FOUND THEN
                        IF v_estado = 'PendienteDeConfirmar' THEN
                            pendientes := pg_catalog.array_append(pendientes, v_destino.contrato);
                        END IF;
                        CONTINUE;
                    END IF;
                    SELECT c."CentroId" INTO v_centro FROM public."ContratosAcceso" c
                     WHERE c."TenantId" = p_tce AND c."Id" = v_destino.contrato;
                    INSERT INTO public."AsignacionesTrabajadorContratoAcceso"
                           ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId", "TrabajadorId", "Estado",
                            "AsignadaPorUsuarioId", "AsignadaPorTenantTce", "AsignadaEnUtc")
                    VALUES (v_destino.asignacion, p_tec, p_tce, v_destino.contrato, v_centro, p_trabajador, 'PendienteDeConfirmar',
                            '{{SinUsuario}}', true, pg_catalog.clock_timestamp());
                    v_respuesta := public.app_inbound_tce_decidir_asignacion(v_destino.contrato, v_destino.asignacion, true, false);
                    IF v_respuesta IS DISTINCT FROM 'Confirmada' THEN
                        motivo := CASE WHEN v_respuesta = 'SuperaCupo' THEN 'SuperaCupo' ELSE 'NoEncontrada' END;
                        RETURN;
                    END IF;
                    nuevas := pg_catalog.array_append(nuevas, v_destino.asignacion);
                END LOOP;
            END;
            $$;

            -- Antes de mirar el DNI: agotado, responde lo mismo exista o no. Los dos candados, siempre en este orden y hasta el
            -- final de la transacción, ponen en fila los intentos del Tenant TCE y los de la persona, que cuentan en todos.
            CREATE FUNCTION public.app_inbound_tce_exigir_limite_dni(p_tce uuid, p_usuario uuid)
                RETURNS void
                LANGUAGE plpgsql VOLATILE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_ahora timestamp with time zone;
            BEGIN
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_tce_trabajador:tenant:' || p_tce::text, 0));
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_tce_trabajador:usuario:' || p_usuario::text, 0));
                v_ahora := pg_catalog.clock_timestamp();
                IF (SELECT pg_catalog.count(*) FROM public."RegistrosAuditoria" r
                     WHERE r."Accion" = '{{AccionNoGuardado}}' AND r."UsuarioId" = p_usuario
                       AND r."FechaUtc" > v_ahora - interval '1 hour') >= {{LimitePorUsuarioHora}}
                   OR (SELECT pg_catalog.count(*) FROM public."RegistrosAuditoria" r
                        WHERE r."Accion" = '{{AccionNoGuardado}}' AND r."TenantId" = p_tce AND r."UsuarioId" IS NOT NULL
                          AND r."FechaUtc" > v_ahora - interval '24 hours') >= {{LimitePorTenantDia}} THEN
                    RAISE EXCEPTION 'Límite de intentos con documentos de identidad superado: vuelve a intentarlo más tarde.' USING ERRCODE = '54000';
                END IF;
            END;
            $$;

            -- La fila del Tenant TEC no dice quién fue (P-4) ni por qué vía: 'Desconocida', porque un nulo se leería como Normal.
            CREATE FUNCTION public.app_inbound_tce_registrar(p_tenant uuid, p_tipo text, p_entidad uuid, p_accion text, p_antes jsonb, p_despues jsonb, p_usuario uuid, p_via text, p_via_id uuid)
                RETURNS void
                LANGUAGE sql VOLATILE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
              INSERT INTO public."RegistrosAuditoria"
                     ("Id", "FechaUtc", "TenantId", "EntidadTipo", "EntidadId", "Accion", "DatosAntes", "DatosDespues",
                      "UsuarioId", "ActorRealUsuarioId", "ViaAcceso", "ViaAccesoId", "TipoActor")
              VALUES (public.app_inbound_nuevo_id(), pg_catalog.clock_timestamp(), p_tenant, p_tipo, p_entidad, p_accion,
                      p_antes::text, p_despues::text, p_usuario, p_usuario, p_via, p_via_id, 'Persona');
            $$;

            -- El intento que miró el DNI y no guardó la ficha: en los dos Tenants, sin el DNI ni el Id de nadie. Cuenta para el límite.
            CREATE FUNCTION public.app_inbound_tce_registrar_no_guardado(p_tce uuid, p_tec uuid, p_contrato uuid, p_resultado text, p_usuario uuid, p_via text, p_via_id uuid)
                RETURNS void
                LANGUAGE plpgsql VOLATILE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_datos jsonb := pg_catalog.jsonb_build_object('Resultado', p_resultado, 'ContratoAccesoId', p_contrato, 'TenantTceId', p_tce,
                                                               'CorrelacionId', public.app_inbound_nuevo_id());
            BEGIN
                PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('app_inbound_tce_trabajador:tenant:' || p_tce::text, 0));
                PERFORM public.app_inbound_tce_registrar(p_tce, 'ContratoAcceso', p_contrato, '{{AccionNoGuardado}}', NULL, v_datos, p_usuario, p_via, p_via_id);
                PERFORM public.app_inbound_tce_registrar(p_tec, 'ContratoAcceso', p_contrato, '{{AccionNoGuardado}}', NULL, v_datos, NULL, 'Desconocida', NULL);
            END;
            $$;

            -- El cambio guardado: valores solo en el Tenant TEC, persona solo en el Tenant TCE, y el recálculo del estado del
            -- Trabajador y su Empresa, que el detector no ve porque no pasa por EF.
            CREATE FUNCTION public.app_inbound_tce_registrar_guardado(p_tce uuid, p_tec uuid, p_contrato uuid, p_trabajador uuid, p_accion text,
                    p_antes jsonb, p_despues jsonb, p_nuevas uuid[], p_usuario uuid, p_via text, p_via_id uuid)
                RETURNS void
                LANGUAGE plpgsql VOLATILE
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_comun jsonb := pg_catalog.jsonb_build_object('ContratoAccesoId', p_contrato, 'TenantTceId', p_tce,
                                                               'CorrelacionId', public.app_inbound_nuevo_id());
                v_asignacion record;
            BEGIN
                IF p_despues <> '{}'::jsonb THEN
                    PERFORM public.app_inbound_tce_registrar(p_tec, 'Trabajador', p_trabajador, p_accion, p_antes, p_despues || v_comun, NULL, 'Desconocida', NULL);
                    PERFORM public.app_inbound_tce_registrar(p_tce, 'TrabajadorContratista', p_trabajador, p_accion, NULL,
                        pg_catalog.jsonb_build_object('Campos', (SELECT pg_catalog.jsonb_agg(k ORDER BY k) FROM pg_catalog.jsonb_object_keys(p_despues) k)) || v_comun,
                        p_usuario, p_via, p_via_id);
                END IF;
                FOR v_asignacion IN SELECT a."Id", a."ContratoAccesoId" FROM public."AsignacionesTrabajadorContratoAcceso" a
                                     WHERE a."TenantId" = p_tec AND a."Id" = ANY (p_nuevas) ORDER BY a."Id" LOOP
                    PERFORM public.app_inbound_tce_registrar(t.tenant, 'AsignacionTrabajadorContratoAcceso', v_asignacion."Id", 'AsignacionConfirmada', NULL,
                        v_comun || pg_catalog.jsonb_build_object('Estado', 'Confirmada', 'ContratoAccesoId', v_asignacion."ContratoAccesoId", 'AsignadaPorTenantTce', true),
                        t.usuario, t.via, t.via_id)
                       FROM (VALUES (p_tec, NULL::uuid, 'Desconocida', NULL::uuid), (p_tce, p_usuario, p_via, p_via_id)) AS t(tenant, usuario, via, via_id);
                END LOOP;
                INSERT INTO public."RecalculosPendientes" ("Id", "Ambito", "EntidadId", "Motivo", "CreadoEnUtc", "IntentoEnUtc", "Intentos", "TenantId")
                SELECT public.app_inbound_nuevo_id(), r.ambito, r.id, p_accion, pg_catalog.now(), NULL, 0, p_tec
                  FROM (SELECT 1::smallint AS ambito, t."Id" AS id FROM public."Trabajadores" t WHERE t."TenantId" = p_tec AND t."Id" = p_trabajador
                        UNION ALL
                        SELECT 2::smallint, t."EmpresaId" FROM public."Trabajadores" t WHERE t."TenantId" = p_tec AND t."Id" = p_trabajador) r
                 WHERE NOT EXISTS (
                    SELECT 1 FROM public."RecalculosPendientes" p
                     WHERE p."TenantId" = p_tec AND p."IntentoEnUtc" IS NULL
                       AND (p."EntidadId" IS NULL OR (p."Ambito" = r.ambito AND p."EntidadId" = r.id))
                     FOR KEY SHARE OF p SKIP LOCKED);
            END;
            $$;

            """;

        private const string Alta =
            """
            CREATE FUNCTION public.app_inbound_tce_alta_trabajador(p_contrato uuid, p_id uuid, p_nombre text, p_apellidos text, p_dni text, p_puesto text,
                    p_tipo_contratacion integer, p_destinos uuid[], p_asignaciones uuid[], p_via text, p_via_id uuid, OUT resultado text, OUT destinos_pendientes uuid[])
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
                v_usuario uuid;
                v_tec uuid;
                v_empresa uuid;
                v_filas integer;
                v_asignado record;
            BEGIN
            {{Guardas}}    IF p_id IS NULL OR p_tipo_contratacion IS NULL THEN
                    RAISE EXCEPTION 'Faltan datos del alta del Trabajador.' USING ERRCODE = '22004';
                END IF;
                -- El contrato del alta es uno de los destinos, si los hay: la relación nace en el contrato que la demuestra.
                IF p_tipo_contratacion NOT IN (0, 1, 2, 3)
                   OR (pg_catalog.cardinality(p_destinos) > 0 AND NOT p_contrato = ANY (p_destinos)) THEN
                    RAISE EXCEPTION 'Los datos del alta del Trabajador no son válidos.' USING ERRCODE = '22023';
                END IF;
                destinos_pendientes := '{}';
                resultado := 'NoEncontrada';
                v_tec := public.app_inbound_tce_bloquear_para_escribir(v_tce, p_contrato, p_destinos, p_id);
                IF v_tec IS NULL THEN
                    RETURN;
                END IF;
                v_empresa := public.app_inbound_empresa_propia_unica(v_tec);
                IF v_empresa IS NULL THEN
                    RETURN;
                END IF;

                -- Repetición tras perder la respuesta: solo con la relación todavía vigente (R3), antes del límite y del DNI.
                IF EXISTS (SELECT 1 FROM public."Trabajadores" t WHERE t."Id" = p_id) THEN
                    IF public.app_inbound_tce_relacion_trabajador(v_tce, v_tec, p_contrato, p_id) IN ('Confirmada', 'Alta')
                       AND EXISTS (SELECT 1 FROM public."AltasTrabajadorPorTce" al
                                    WHERE al."TenantId" = v_tec AND al."TenantTceId" = v_tce
                                      AND al."ContratoAccesoId" = p_contrato AND al."TrabajadorId" = p_id)
                       AND EXISTS (SELECT 1 FROM public."Trabajadores" t
                                    WHERE t."TenantId" = v_tec AND t."Id" = p_id
                                      AND t."Nombre" = p_nombre AND t."Apellidos" = p_apellidos AND t."Dni" = p_dni
                                      AND t."Puesto" IS NOT DISTINCT FROM p_puesto AND t."TipoContratacion" = p_tipo_contratacion) THEN
                        resultado := 'Creado';
                    END IF;
                    RETURN;
                END IF;

                PERFORM public.app_inbound_tce_exigir_limite_dni(v_tce, v_usuario);
                BEGIN
                    INSERT INTO public."Trabajadores" ("Id", "TenantId", "EmpresaId", "Nombre", "Apellidos", "Dni", "Puesto", "TipoContratacion",
                                                       "CreadoEnUtc", "EstaEliminado", "Version")
                    VALUES (p_id, v_tec, v_empresa, p_nombre, p_apellidos, p_dni, p_puesto, p_tipo_contratacion,
                            pg_catalog.clock_timestamp(), false, public.app_inbound_nuevo_id())
                    ON CONFLICT ("TenantId", "Dni") WHERE "Dni" IS NOT NULL DO NOTHING;
                    GET DIAGNOSTICS v_filas = ROW_COUNT;
                    IF v_filas = 0 THEN
                        resultado := 'DniExistente';
                        RAISE EXCEPTION 'Se deshace el alta.' USING ERRCODE = 'TLV01';
                    END IF;
                    INSERT INTO public."AltasTrabajadorPorTce" ("Id", "TenantId", "TrabajadorId", "TenantTceId", "ContratoAccesoId", "CreadaEnUtc")
                    VALUES (public.app_inbound_nuevo_id(), v_tec, p_id, v_tce, p_contrato, pg_catalog.clock_timestamp());
                    SELECT * INTO v_asignado FROM public.app_inbound_tce_asignar_destinos(v_tce, v_tec, p_id, p_destinos, p_asignaciones);
                    IF v_asignado.motivo IS NOT NULL THEN
                        resultado := v_asignado.motivo;
                        RAISE EXCEPTION 'Se deshace el alta.' USING ERRCODE = 'TLV01';
                    END IF;
                    resultado := 'Creado';
                EXCEPTION WHEN SQLSTATE 'TLV01' THEN
                    -- Solo el código propio: cualquier otro error, 40P01 incluido, sale y deshace la transacción entera.
                    PERFORM public.app_inbound_tce_registrar_no_guardado(v_tce, v_tec, p_contrato, resultado, v_usuario, p_via, p_via_id);
                    RETURN;
                END;
                PERFORM public.app_inbound_tce_registrar_guardado(v_tce, v_tec, p_contrato, p_id, '{{AccionAlta}}', NULL,
                    pg_catalog.jsonb_build_object('Nombre', p_nombre, 'Apellidos', p_apellidos, 'Dni', p_dni, 'Puesto', p_puesto,
                                                  'TipoContratacion', p_tipo_contratacion),
                    v_asignado.nuevas, v_usuario, p_via, p_via_id);
            END;
            $$;

            """;

        private const string Correccion =
            """
            CREATE FUNCTION public.app_inbound_tce_corregir_trabajador(p_contrato uuid, p_trabajador uuid, p_version uuid, p_nombre text, p_apellidos text,
                    p_dni text, p_puesto text, p_destinos uuid[], p_asignaciones uuid[], p_via text, p_via_id uuid, OUT resultado text, OUT destinos_pendientes uuid[])
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            DECLARE
                v_tce uuid;
                v_usuario uuid;
                v_tec uuid;
                v_relacion text;
                v_actual record;
                v_cambia_dni boolean;
                v_antes jsonb := '{}';
                v_despues jsonb := '{}';
                v_asignado record;
                v_restriccion text;
            BEGIN
            {{Guardas}}    IF p_trabajador IS NULL OR p_version IS NULL THEN
                    RAISE EXCEPTION 'Faltan el Trabajador o su versión.' USING ERRCODE = '22004';
                END IF;
                destinos_pendientes := '{}';
                resultado := 'NoEncontrada';
                v_tec := public.app_inbound_tce_bloquear_para_escribir(v_tce, p_contrato, p_destinos, p_trabajador);
                IF v_tec IS NULL THEN
                    RETURN;
                END IF;
                v_relacion := public.app_inbound_tce_relacion_trabajador(v_tce, v_tec, p_contrato, p_trabajador);
                -- Una asignación por confirmar deja corregir (R2), pero no sirve de puente hacia otro contrato. Un destino retirado
                -- se niega aquí, antes del límite y del DNI: la respuesta no depende de ningún documento.
                IF v_relacion IS NULL
                   OR (v_relacion = 'Pendiente' AND EXISTS (SELECT 1 FROM pg_catalog.unnest(p_destinos) d WHERE d <> p_contrato))
                   OR public.app_inbound_tce_destino_retirado(v_tce, v_tec, p_trabajador, p_destinos) THEN
                    RETURN;
                END IF;
                SELECT t."Nombre", t."Apellidos", t."Dni", t."Puesto", t."Version" INTO v_actual
                  FROM public."Trabajadores" t WHERE t."TenantId" = v_tec AND t."Id" = p_trabajador;
                IF v_actual."Version" IS DISTINCT FROM p_version THEN
                    resultado := 'Conflicto';
                    RETURN;
                END IF;

                v_cambia_dni := v_actual."Dni" IS DISTINCT FROM p_dni;
                IF v_actual."Nombre" IS DISTINCT FROM p_nombre THEN
                    v_antes := v_antes || pg_catalog.jsonb_build_object('Nombre', v_actual."Nombre");
                    v_despues := v_despues || pg_catalog.jsonb_build_object('Nombre', p_nombre);
                END IF;
                IF v_actual."Apellidos" IS DISTINCT FROM p_apellidos THEN
                    v_antes := v_antes || pg_catalog.jsonb_build_object('Apellidos', v_actual."Apellidos");
                    v_despues := v_despues || pg_catalog.jsonb_build_object('Apellidos', p_apellidos);
                END IF;
                IF v_cambia_dni THEN
                    v_antes := v_antes || pg_catalog.jsonb_build_object('Dni', v_actual."Dni");
                    v_despues := v_despues || pg_catalog.jsonb_build_object('Dni', p_dni);
                    PERFORM public.app_inbound_tce_exigir_limite_dni(v_tce, v_usuario);
                END IF;
                IF v_actual."Puesto" IS DISTINCT FROM p_puesto THEN
                    v_antes := v_antes || pg_catalog.jsonb_build_object('Puesto', v_actual."Puesto");
                    v_despues := v_despues || pg_catalog.jsonb_build_object('Puesto', p_puesto);
                END IF;

                BEGIN
                    IF v_despues <> '{}'::jsonb THEN
                        -- Por Id: cambiar de NIE a DNI, o al revés, conserva la ficha, sus Documentos y sus asignaciones (R5).
                        UPDATE public."Trabajadores" t
                           SET "Nombre" = p_nombre, "Apellidos" = p_apellidos, "Dni" = p_dni, "Puesto" = p_puesto,
                               "MarcaExtranjeroCobrable" = CASE WHEN v_cambia_dni THEN NULL ELSE t."MarcaExtranjeroCobrable" END,
                               "Version" = public.app_inbound_nuevo_id()
                         WHERE t."TenantId" = v_tec AND t."Id" = p_trabajador;
                    END IF;
                    SELECT * INTO v_asignado FROM public.app_inbound_tce_asignar_destinos(v_tce, v_tec, p_trabajador, p_destinos, p_asignaciones);
                    IF v_asignado.motivo IS NOT NULL THEN
                        resultado := v_asignado.motivo;
                        RAISE EXCEPTION 'Se deshace la corrección.' USING ERRCODE = 'TLV01';
                    END IF;
                EXCEPTION
                    WHEN SQLSTATE 'TLV01' THEN
                        -- Si el DNI no cambiaba, la respuesta no dice nada de ningún documento: ni se registra ni cuenta.
                        IF v_cambia_dni THEN
                            PERFORM public.app_inbound_tce_registrar_no_guardado(v_tce, v_tec, p_contrato, resultado, v_usuario, p_via, p_via_id);
                        END IF;
                        RETURN;
                    WHEN unique_violation THEN
                        GET STACKED DIAGNOSTICS v_restriccion = CONSTRAINT_NAME;
                        IF v_restriccion IS DISTINCT FROM 'IX_Trabajadores_TenantId_Dni' THEN
                            RAISE;
                        END IF;
                        resultado := 'DniExistente';
                        PERFORM public.app_inbound_tce_registrar_no_guardado(v_tce, v_tec, p_contrato, resultado, v_usuario, p_via, p_via_id);
                        RETURN;
                END;
                destinos_pendientes := v_asignado.pendientes;
                IF v_despues = '{}'::jsonb AND pg_catalog.cardinality(v_asignado.nuevas) = 0 THEN
                    resultado := 'SinCambios';
                    RETURN;
                END IF;
                resultado := 'Corregido';
                PERFORM public.app_inbound_tce_registrar_guardado(v_tce, v_tec, p_contrato, p_trabajador, '{{AccionCorreccion}}', v_antes, v_despues,
                    v_asignado.nuevas, v_usuario, p_via, p_via_id);
            END;
            $$;

            """;

        /// <summary>
        /// La lectura ampliada: el texto de la <c>_v2</c>, con las mismas comprobaciones y el mismo testigo, más las altas
        /// propias sin asignar, el puesto, la versión y si se puede corregir. El DNI sale confirmado (D7) o si se puede
        /// corregir (R2), y el puesto igual; en una asignación rechazada o retirada, no. La versión solo sale si se puede corregir.
        /// </summary>
        private static string Lectura()
        {
            const string InicioSelect = "        SELECT a.\"Id\", a.\"TrabajadorId\"";
            const string Fin = "END;\n$$;\n";
            var v2 = AnadeLecturaAsignacionesConTestigo.CreaLecturaConTestigo;
            var desde = v2.IndexOf(InicioSelect, StringComparison.Ordinal);
            var hasta = desde < 0 ? -1 : v2.IndexOf(Fin, desde, StringComparison.Ordinal);
            if (hasta < 0)
                throw new InvalidOperationException("La lectura de asignaciones con testigo ya no tiene la forma esperada.");
            var cabecera = v2[..desde]
                .Replace("app_inbound_tce_asignaciones_del_contrato_v2", "app_inbound_tce_trabajadores_del_contrato", StringComparison.Ordinal);
            const string UltimaColumna = "\"DecididaEnUtc\" timestamp with time zone)";
            if (cabecera.IndexOf(UltimaColumna, StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("La lectura de asignaciones con testigo ya no devuelve las columnas esperadas.");
            cabecera = cabecera.Replace(UltimaColumna,
                "\"DecididaEnUtc\" timestamp with time zone, \"Puesto\" text, \"Version\" uuid, \"Corregible\" boolean)", StringComparison.Ordinal);
            return cabecera + SelectLectura.ReplaceLineEndings("\n") + "\n" + Fin;
        }

        private const string SelectLectura =
            """
                    SELECT f.asignacion, t."Id", t."Nombre"::text, t."Apellidos"::text,
                           CASE WHEN f.estado = 'Confirmada' OR f.corregible THEN t."Dni"::text END,
                           f.estado, f.centro, f.asignada, f.decidida,
                           CASE WHEN f.estado = 'Confirmada' OR f.corregible THEN t."Puesto"::text END,
                           CASE WHEN f.corregible THEN t."Version" END, f.corregible
                      FROM (SELECT a."Id" AS asignacion, a."TrabajadorId" AS trabajador, a."Estado"::text AS estado, a."CentroId" AS centro,
                                   a."AsignadaEnUtc" AS asignada, a."DecididaEnUtc" AS decidida,
                                   a."RetiradaEnUtc" IS NULL AND a."Estado" <> 'Rechazada'
                                   AND public.app_inbound_tce_contrato_admite_escritura(v_tce, v_lec.tenant_contratista, p_contrato, v_hoy)
                                   AND public.app_inbound_tce_relacion_trabajador(v_tce, v_lec.tenant_contratista, p_contrato, a."TrabajadorId") IS NOT NULL AS corregible
                              FROM public."AsignacionesTrabajadorContratoAcceso" a
                             WHERE a."TenantId" = v_lec.tenant_contratista AND a."TenantTceId" = v_tce
                               AND a."ContratoAccesoId" = p_contrato AND a."CentroId" = v_lec.centro_id
                               AND (a."RetiradaEnUtc" IS NULL OR a."Estado" = 'Rechazada')
                            UNION ALL
                            SELECT NULL, al."TrabajadorId", NULL, NULL, NULL, NULL, true
                              FROM public."AltasTrabajadorPorTce" al
                             WHERE al."TenantId" = v_lec.tenant_contratista AND al."TenantTceId" = v_tce AND al."ContratoAccesoId" = p_contrato
                               AND public.app_inbound_tce_contrato_admite_escritura(v_tce, v_lec.tenant_contratista, p_contrato, v_hoy)
                               AND public.app_inbound_tce_relacion_trabajador(v_tce, v_lec.tenant_contratista, p_contrato, al."TrabajadorId") = 'Alta') f
                      JOIN public."Trabajadores" t ON t."TenantId" = v_lec.tenant_contratista AND t."Id" = f.trabajador
                     WHERE EXISTS (SELECT 1 FROM consumo)
                       AND NOT t."EstaEliminado" AND t."AnonimizadoEnUtc" IS NULL
                     ORDER BY t."Apellidos", t."Nombre", f.asignada, f.asignacion;
            """;

        /// <summary>Las funciones internas, en orden inverso a sus dependencias, y las públicas.</summary>
        public static readonly string[] FirmasInternas =
        [
            "app_inbound_tce_registrar_guardado(uuid, uuid, uuid, uuid, text, jsonb, jsonb, uuid[], uuid, text, uuid)",
            "app_inbound_tce_registrar_no_guardado(uuid, uuid, uuid, text, uuid, text, uuid)",
            "app_inbound_tce_registrar(uuid, text, uuid, text, jsonb, jsonb, uuid, text, uuid)",
            "app_inbound_tce_exigir_limite_dni(uuid, uuid)",
            "app_inbound_tce_asignar_destinos(uuid, uuid, uuid, uuid[], uuid[])",
            "app_inbound_tce_destino_retirado(uuid, uuid, uuid, uuid[])",
            "app_inbound_tce_bloquear_para_escribir(uuid, uuid, uuid[], uuid)",
            "app_inbound_tce_relacion_trabajador(uuid, uuid, uuid, uuid)",
            "app_inbound_empresa_propia_unica(uuid)",
            "app_inbound_tce_contrato_admite_escritura(uuid, uuid, uuid, date)",
        ];

        public static readonly string[] FirmasPublicas =
        [
            "app_inbound_tce_alta_trabajador(uuid, uuid, text, text, text, text, integer, uuid[], uuid[], text, uuid)",
            "app_inbound_tce_corregir_trabajador(uuid, uuid, uuid, text, text, text, text, uuid[], uuid[], text, uuid)",
            "app_inbound_tce_trabajadores_del_contrato(uuid, uuid)",
        ];

        /// <summary>
        /// RLS, privilegios e inmutabilidad de <c>AltasTrabajadorPorTce</c>, y las reglas de <c>AsignadaPorTenantTce</c>: el
        /// runtime no puede insertarla a true y no cambia después. Va tras crear la tabla y la columna.
        /// </summary>
        public static string Protege { get; } =
            ("""
            ALTER TABLE public."AltasTrabajadorPorTce" ENABLE ROW LEVEL SECURITY;
            ALTER TABLE ONLY public."AltasTrabajadorPorTce" FORCE ROW LEVEL SECURITY;
            CREATE POLICY aislamiento_tenant ON public."AltasTrabajadorPorTce"
                USING ("TenantId" = (SELECT public.app_ctx_tenant_id()))
                WITH CHECK ("TenantId" = (SELECT public.app_ctx_tenant_id()));
            REVOKE ALL ON TABLE public."AltasTrabajadorPorTce" FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT SELECT ON TABLE public."AltasTrabajadorPorTce" TO cae_app_runtime;
            CREATE FUNCTION public.alta_trabajador_por_tce_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                RAISE EXCEPTION 'El alta % no cambia: dice quién dio de alta al Trabajador.', OLD."Id" USING ERRCODE = 'check_violation';
            END;
            $$;
            CREATE TRIGGER "TR_AltasTrabajadorPorTce_Inmutable" BEFORE UPDATE ON public."AltasTrabajadorPorTce" FOR EACH ROW EXECUTE FUNCTION public.alta_trabajador_por_tce_inmutable();
            CREATE POLICY asignada_por_tce_solo_por_funcion ON public."AsignacionesTrabajadorContratoAcceso"
                AS RESTRICTIVE FOR INSERT TO cae_app_runtime, cae_app_aprovisionamiento
                WITH CHECK (NOT "AsignadaPorTenantTce");

            """ + Disparador(conProcedencia: true)).ReplaceLineEndings("\n");

        /// <summary>Lo contrario de <see cref="Protege"/>, antes de quitar la columna y la tabla.</summary>
        public static string Desprotege { get; } =
            ("""
            LOCK TABLE public."AltasTrabajadorPorTce", public."AsignacionesTrabajadorContratoAcceso" IN SHARE ROW EXCLUSIVE MODE;
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                    RAISE EXCEPTION 'El rol % no evita la RLS: no puede comprobar si hay Trabajadores dados de alta o asignados por un Tenant TCE.', current_user;
                END IF;
                IF EXISTS (SELECT 1 FROM public."AltasTrabajadorPorTce")
                   OR EXISTS (SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "AsignadaPorTenantTce") THEN
                    RAISE EXCEPTION 'Hay Trabajadores dados de alta o asignados por un Tenant TCE: revertir perdería quién lo hizo.';
                END IF;
            END;
            $$;

            """ + Disparador(conProcedencia: false) +
            """
            DROP POLICY asignada_por_tce_solo_por_funcion ON public."AsignacionesTrabajadorContratoAcceso";
            DROP POLICY aislamiento_tenant ON public."AltasTrabajadorPorTce";
            DROP TRIGGER "TR_AltasTrabajadorPorTce_Inmutable" ON public."AltasTrabajadorPorTce";
            DROP FUNCTION public.alta_trabajador_por_tce_inmutable();

            """).ReplaceLineEndings("\n");

        // El disparador de AnadeEstadoConfirmacionAsignaciones, con la procedencia entre lo que no cambia cuando conProcedencia.
        private static string Disparador(bool conProcedencia) =>
            $$"""
            CREATE OR REPLACE FUNCTION public.asignacion_trabajador_contrato_inmutable() RETURNS trigger
                LANGUAGE plpgsql
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."RetiradaEnUtc" IS NOT NULL OR NEW."RetiradaPorUsuarioId" IS NOT NULL THEN
                        RAISE EXCEPTION 'La asignación % nace vigente: la retirada es su transición, no un dato del alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    IF NEW."Estado" IS DISTINCT FROM 'PendienteDeConfirmar' OR NEW."DecididaEnUtc" IS NOT NULL THEN
                        RAISE EXCEPTION 'La asignación % nace pendiente de confirmar: la confirma o la rechaza el Tenant TCE, no quien la da de alta.', NEW."Id"
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END IF;
                IF OLD."RetiradaEnUtc" IS NOT NULL THEN
                    RAISE EXCEPTION 'La asignación % está retirada: la fila ya no cambia.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF NEW."Id" IS DISTINCT FROM OLD."Id"
                   OR NEW."TenantId" IS DISTINCT FROM OLD."TenantId"
                   OR NEW."TenantTceId" IS DISTINCT FROM OLD."TenantTceId"
                   OR NEW."ContratoAccesoId" IS DISTINCT FROM OLD."ContratoAccesoId"
                   OR NEW."CentroId" IS DISTINCT FROM OLD."CentroId"
                   OR NEW."TrabajadorId" IS DISTINCT FROM OLD."TrabajadorId"
                   OR NEW."AsignadaPorUsuarioId" IS DISTINCT FROM OLD."AsignadaPorUsuarioId"{{(conProcedencia ? "\n       OR NEW.\"AsignadaPorTenantTce\" IS DISTINCT FROM OLD.\"AsignadaPorTenantTce\"" : "")}}
                   OR NEW."AsignadaEnUtc" IS DISTINCT FROM OLD."AsignadaEnUtc"
                THEN
                    RAISE EXCEPTION 'La asignación % no cambia lo que asignó: se retira y se asigna otra vez.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF OLD."Estado" <> 'PendienteDeConfirmar' AND NEW."Estado" = 'PendienteDeConfirmar' THEN
                    RAISE EXCEPTION 'La asignación % ya está decidida por el Tenant TCE: no vuelve a pendiente.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                IF OLD."Estado" = 'Rechazada' AND NEW."Estado" = 'Confirmada' THEN
                    RAISE EXCEPTION 'La asignación % está rechazada por el Tenant TCE: no se reabre la lectura, se asigna otra vez.', OLD."Id"
                        USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$;

            """;
        /// <summary>Todas las funciones y sus privilegios. Exige la tabla AltasTrabajadorPorTce y la columna AsignadaPorTenantTce.</summary>
        public static string Crea { get; } = Componer();

        public static string Quita { get; } =
            string.Concat(Array.ConvertAll([.. FirmasPublicas, .. FirmasInternas], f => $"DROP FUNCTION public.{f};\n"));

        private static string Componer()
        {
            var funciones = (Internas + Alta + Correccion)
                .Replace("{{Guardas}}", Guardas, StringComparison.Ordinal)
                .Replace("{{SinUsuario}}", SinUsuario, StringComparison.Ordinal)
                .Replace("{{AccionNoGuardado}}", AccionNoGuardado, StringComparison.Ordinal)
                .Replace("{{AccionAlta}}", AccionAlta, StringComparison.Ordinal)
                .Replace("{{AccionCorreccion}}", AccionCorreccion, StringComparison.Ordinal)
                .Replace("{{LimitePorUsuarioHora}}", LimitePorUsuarioHora.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{{LimitePorTenantDia}}", LimitePorTenantDia.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            if (funciones.Contains("{{", StringComparison.Ordinal))
                throw new InvalidOperationException("Queda un marcador sin sustituir en el SQL de escritura de Trabajadores.");
            var privilegios = string.Concat(Array.ConvertAll(FirmasInternas,
                                  f => $"REVOKE ALL ON FUNCTION public.{f} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;\n"))
                              + string.Concat(Array.ConvertAll(FirmasPublicas,
                                  f => $"REVOKE ALL ON FUNCTION public.{f} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;\n"
                                       + $"GRANT EXECUTE ON FUNCTION public.{f} TO cae_app_runtime;\n"));
            // La relación y la escritura del contrato las usa el cuerpo de otras funciones SQL, que PostgreSQL valida al crearlas:
            // con check_function_bodies apagado, el orden de creación no importa.
            return ("SET LOCAL check_function_bodies = off;\n" + funciones + Lectura() + privilegios
                    + "SET LOCAL check_function_bodies = on;\n").ReplaceLineEndings("\n");
        }
    }
}
