using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// IN-44, parte 2b3, sin base de datos: la migración <see cref="LecturaInboundPorParticipacion"/> reescribe cinco funciones de
/// la lectura Inbound entre Tenants para que el Tenant de la Empresa contratista (Tenant TEC) salga de la participación y no
/// de la columna de compatibilidad del contrato. Aquí se fija el texto que una revisión podría romper sin ponerla en rojo en
/// local: qué cambia en cada función, que no cambia nada más y a qué vuelve el Down. Qué devuelven bajo
/// <c>cae_app_runtime</c> lo mide la suite de integración, solo en CI.
/// </summary>
public class LecturaInboundPorParticipacionTests
{
    private static List<string> Up => SqlDe(new LecturaInboundPorParticipacion().UpOperations);

    private static List<string> Down => SqlDe(new LecturaInboundPorParticipacion().DownOperations);

    private static List<string> SqlDe(IReadOnlyList<MigrationOperation> operaciones)
    {
        operaciones.Should().AllBeOfType<SqlOperation>("la migración solo reescribe funciones: ni tablas, ni columnas, ni índices");
        return [.. operaciones.Cast<SqlOperation>().Select(o => o.Sql)];
    }

    /// <summary>
    /// Las sentencias SQL de una migración posterior que redefine <c>app_inbound_tec_requerimientos()</c>. Las de B-15b y el
    /// segundo corte de X-2 solo reescriben funciones (<see cref="SqlDe"/>). B15b-5 (<see cref="RetirarConFechaAjustesYActividadesContrato"/>)
    /// cambia además el esquema de sus dos tablas con operaciones de EF: se ignoran solo las de esta lista cerrada, que no
    /// pueden definir una función, y cualquier otra la pone en rojo.
    /// </summary>
    private static List<string> SqlDeLaRedefinicion(Migration migracion, IReadOnlyList<MigrationOperation> operaciones)
    {
        if (migracion is AnadeLecturaPerfilesDelContratoInbound)
        {
            // IN-43b, PR 1: además del SQL, solo baja y vuelve a dar de alta los dos CHECK de tipo, por tabla y nombre, tanto
            // en el Up como en el Down. Ni columnas, ni índices, ni otro CHECK.
            (string Tabla, string Nombre)[] checks =
            [
                ("SenalesInbound", "CK_SenalesInbound_Tipo"),
                ("AccesosLecturaInbound", "CK_AccesosLecturaInbound_DocumentoSegunTipo"),
            ];
            var deEsquemaPerfiles = operaciones.Where(o => o is not SqlOperation).ToList();
            deEsquemaPerfiles.Should().HaveCount(4).And.OnlyContain(o => o is DropCheckConstraintOperation || o is AddCheckConstraintOperation,
                "IN-43b, PR 1 solo amplía (o devuelve) dos CHECK de tipo");
            deEsquemaPerfiles.OfType<DropCheckConstraintOperation>().Select(o => (o.Table, o.Name)).Should().BeEquivalentTo(checks);
            deEsquemaPerfiles.OfType<AddCheckConstraintOperation>().Select(o => (o.Table, o.Name)).Should().BeEquivalentTo(checks);
            return [.. operaciones.OfType<SqlOperation>().Select(o => o.Sql)];
        }

        if (migracion is not RetirarConFechaAjustesYActividadesContrato)
            return SqlDe(operaciones);

        Type[] deEsquema =
        [
            typeof(AddColumnOperation), typeof(DropColumnOperation), typeof(AddCheckConstraintOperation),
            typeof(DropCheckConstraintOperation), typeof(CreateIndexOperation), typeof(DropIndexOperation),
        ];
        operaciones.Where(o => o is not SqlOperation).Should().OnlyContain(o => deEsquema.Contains(o.GetType()),
            "B15b-5 solo cambia columnas, CHECK e índices de sus tablas; la función se redefine únicamente con SQL");
        return [.. operaciones.OfType<SqlOperation>().Select(o => o.Sql)];
    }

    private static string Plano(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();

    [Fact]
    public void El_Up_reescribe_la_auxiliar_y_las_cuatro_lecturas_inversas_sin_tocar_privilegios_ni_politicas()
    {
        Up.Should().HaveCount(5);
        Up[0].Should().Be(LecturaInboundPorParticipacion.AuxiliarPorParticipacion);
        Up.Skip(1).Should().Equal(LecturaInboundPorParticipacion.LecturasInversas.Select(LecturaInboundPorParticipacion.PorParticipacion));
        Up.Select(sql => Regex.Match(sql, @"^CREATE OR REPLACE FUNCTION public\.(\w+)\(").Groups[1].Value).Should().Equal(
            "app_inbound_tenant_contratista_del_contrato", "app_inbound_tec_requerimientos", "app_inbound_tec_veredictos",
            "app_inbound_tec_credenciales", "app_inbound_tec_ingresos");

        foreach (var sql in Up.Concat(Down))
        {
            Regex.Matches(sql, @"\bCREATE\s").Should().ContainSingle("cada sentencia reescribe una función y nada más");
            Regex.Matches(sql, @"\b(GRANT|REVOKE|DROP|ALTER|POLICY)\b").Should().BeEmpty(
                "CREATE OR REPLACE conserva propietario y privilegios; la migración no concede, retira ni borra nada");
            sql.TrimEnd().Should().EndWith("$$;", "después del cuerpo de la función no hay nada");
        }
    }

    [Fact]
    public void Cada_lectura_inversa_solo_cambia_el_filtro_del_Tenant_TEC_por_la_participacion_vigente()
    {
        foreach (var original in LecturaInboundPorParticipacion.LecturasInversas)
        {
            var porContrato = LecturaInboundPorParticipacion.PorContrato(original);
            var porParticipacion = LecturaInboundPorParticipacion.PorParticipacion(original);

            // El texto de partida es el de la migración que creó la función, sin el REVOKE y el GRANT del final.
            var creacion = porContrato.Replace("CREATE OR REPLACE FUNCTION ", "CREATE FUNCTION ");
            original.Should().StartWith(creacion);
            Plano(original[creacion.Length..]).Should().MatchRegex(
                @"^REVOKE ALL ON FUNCTION [^;]+ FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento; GRANT EXECUTE ON FUNCTION [^;]+ TO cae_app_runtime;$");

            Regex.Matches(porContrato, Regex.Escape(LecturaInboundPorParticipacion.FiltroPorContrato)).Should().ContainSingle();
            porContrato.Should().NotContain("ParticipacionesContratoAcceso");

            porParticipacion.Should().NotContain(LecturaInboundPorParticipacion.FiltroPorContrato,
                "la columna de compatibilidad del contrato ya no decide quién lee");
            Regex.Matches(porParticipacion, Regex.Escape(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec))
                .Should().ContainSingle();
            porParticipacion.Replace(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec, LecturaInboundPorParticipacion.FiltroPorContrato)
                .Should().Be(porContrato, "fuera de ese filtro, la firma, las guardas, el gate y el resto del cuerpo son los mismos");

            // Los nombres que usa el filtro nuevo existen en las cuatro funciones y valen lo que el filtro supone.
            porParticipacion.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
                .And.Contain("v_tec := public.app_ctx_tenant_id();")
                .And.Contain("v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;")
                .And.Contain("public.\"ContratosAcceso\" c");
        }
    }

    [Fact]
    public void La_participacion_vigente_es_la_de_D3_y_es_del_Tenant_TEC_del_contexto_firmado()
    {
        // D3 (DECISION_LOG 2026-12-02): empezada y Activa, o Retirada con hoy anterior a su retirada. La Anulada y la eliminada, nunca.
        Plano(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec).Should().Be(
            "EXISTS (SELECT 1 FROM public.\"ParticipacionesContratoAcceso\" pa"
            + " WHERE pa.\"TenantId\" = c.\"TenantId\" AND pa.\"ContratoAccesoId\" = c.\"Id\""
            + " AND pa.\"TenantContratistaId\" = v_tec"
            + " AND NOT pa.\"EstaEliminado\""
            + " AND pa.\"FechaAlta\" <= v_hoy"
            + " AND (pa.\"Estado\" = 'Activa' OR (pa.\"Estado\" = 'Retirada' AND v_hoy < pa.\"FechaRetirada\")))");
    }

    [Fact]
    public void La_auxiliar_devuelve_el_Tenant_TEC_de_las_participaciones_vigentes_y_con_mas_de_uno_falla_cerrada()
    {
        var auxiliar = Plano(LecturaInboundPorParticipacion.AuxiliarPorParticipacion);
        var anterior = Plano(LecturaInboundPorParticipacion.AuxiliarPorContrato);

        auxiliar.Should().Contain(
                "SELECT CASE WHEN count(DISTINCT pa.\"TenantContratistaId\") = 1 THEN (array_agg(pa.\"TenantContratistaId\"))[1] END",
                "con participaciones vigentes de más de un Tenant TEC no elige ninguno: NULL cierra la lectura del Tenant TCE")
            .And.Contain("JOIN public.\"ParticipacionesContratoAcceso\" pa ON pa.\"TenantId\" = c.\"TenantId\" AND pa.\"ContratoAccesoId\" = c.\"Id\"")
            .And.Contain(
                "AND pa.\"TenantContratistaId\" IS NOT NULL AND NOT pa.\"EstaEliminado\" AND pa.\"FechaAlta\" <= p_hoy"
                + " AND (pa.\"Estado\" = 'Activa' OR (pa.\"Estado\" = 'Retirada' AND p_hoy < pa.\"FechaRetirada\"))")
            .And.NotContain("c.\"TenantContratistaId\"", "la columna de compatibilidad del contrato ya no se lee")
            .And.NotContain("SECURITY DEFINER", "la auxiliar sigue leyendo con la identidad de la función pública que la llama");

        // Lo demás no cambia: firma, lenguaje, volatilidad, search_path, filtros del contrato y gate de la línea Inbound.
        var cabecera = anterior[..anterior.IndexOf("SELECT c.\"TenantContratistaId\"", StringComparison.Ordinal)];
        auxiliar.Should().StartWith(cabecera);
        var desdeElContrato = anterior[anterior.IndexOf("WHERE c.\"TenantId\" = p_lector", StringComparison.Ordinal)..];
        var filtrosDelContrato = desdeElContrato[..desdeElContrato.IndexOf(" AND c.\"TenantContratistaId\" IS NOT NULL", StringComparison.Ordinal)];
        var gate = desdeElContrato[desdeElContrato.IndexOf(" AND EXISTS (SELECT 1 FROM public.\"ProductosContratados\"", StringComparison.Ordinal)..];
        filtrosDelContrato.Should().Contain("c.\"Estado\" IN ('Activo', 'Finalizado')").And.Contain("c.\"FechaCierreReal\"");
        auxiliar.Should().Contain(filtrosDelContrato).And.EndWith(gate);
    }

    // Retirar EXECUTE no cambia la definición. Se descarta solo esa coincidencia, nunca la sentencia
    // siguiente de la misma operación ni el resto de las operaciones de la migración.
    private static bool TocaLecturaInversa(string sql) => Regex.IsMatch(sql,
        @"(?<!\bREVOKE\s+EXECUTE\s+ON\s+)\bFUNCTION\s+(""?public""?\s*\.\s*)?""?app_inbound_tec_(requerimientos|veredictos(?:_v2)?|credenciales|ingresos|contratos_vinculados)""?\s*\(",
        RegexOptions.IgnoreCase);

    [Fact]
    public void Retirar_Execute_no_oculta_una_redefinicion_en_la_misma_operacion()
    {
        const string retirada = "REVOKE EXECUTE ON FUNCTION public.app_inbound_tec_veredictos() FROM cae_app_runtime;";
        TocaLecturaInversa(retirada).Should().BeFalse();
        TocaLecturaInversa(retirada + "\nCREATE OR REPLACE FUNCTION public.app_inbound_tec_veredictos()").Should().BeTrue();
        TocaLecturaInversa("DROP FUNCTION \"public\".\"app_inbound_tec_veredictos_v2\"();").Should().BeTrue();
    }

    [Fact]
    public void Ninguna_otra_migracion_redefine_las_lecturas_inversas_que_esta_reescribe_desde_su_texto_de_creacion()
    {
        // El Up parte de la constante de la migración que creó cada lectura inversa, no de la definición vigente. Una
        // migración intermedia que redefiniera una de ellas quedaría revertida en silencio; una posterior tiene que partir
        // del texto por participación. Se vigilan las cuatro lecturas de IN-44 y la de contratos vinculados de B-09a2,
        // que admite Participaciones futuras para decidir y preparar el contrato.
        var definidoras = typeof(LecturaInboundPorParticipacion).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false } && typeof(Migration).IsAssignableFrom(t))
            .Where(t => ((Migration)Activator.CreateInstance(t)!).UpOperations.OfType<SqlOperation>()
                .Any(o => TocaLecturaInversa(o.Sql)))
            .Select(t => t.Name);

        // AlineaLecturaRequerimientosTecConCapas (B-15b), LecturaRequerimientosTecConInclusionesYEquivalencias (segundo corte de
        // X-2) y RetirarConFechaAjustesYActividadesContrato (B15b-5) son posteriores y parten del filtro por participación: lo
        // comprueba la prueba de abajo. EndureceFuncionesDefinerInbound también es posterior: reescribe los ingresos y las
        // credenciales desde PorParticipacion y solo retira EXECUTE de los veredictos; lo fija EndureceFuncionesDefinerInboundTests.
        definidoras.Should().BeEquivalentTo(
            nameof(AnadeLecturaRequerimientosTec), nameof(AnadeLecturaVeredictosTec), nameof(AnadeLecturaCredencialesTec),
            nameof(AnadeLecturaIngresosTec), nameof(AnadeAsignacionYCorteLecturaInbound),
            nameof(LecturaInboundPorParticipacion), nameof(AlineaLecturaRequerimientosTecConCapas),
            nameof(LecturaRequerimientosTecConInclusionesYEquivalencias), nameof(RetirarConFechaAjustesYActividadesContrato),
            // IN-43b, PR 1: parte de la definición de RetirarConFechaAjustesYActividadesContrato (por participación) y solo
            // filtra el Trabajador del «No aplica»; lo comprueba la prueba de abajo y LecturaPerfilesDelContratoEsquemaTests.
            nameof(AnadeLecturaPerfilesDelContratoInbound),
            nameof(EndureceFuncionesDefinerInbound), nameof(AnadeAsignacionConfirmadaParaTce),
            // Parte de AnadeAsignacionConfirmadaParaTce.CredencialesConAsignacion (por participación) y solo cambia el
            // predicado del cierre real y el fin por Centro; lo fija AlineaCierreRealLecturasInboundConAptitudTests.
            nameof(AlineaCierreRealLecturasInboundConAptitud),
            // Posterior: vuelve a crear los veredictos con el filtro por participación (ParticipacionVigenteDelTenantTec) y
            // la asignación Confirmada; lo fija LecturaVeredictosTecPorAsignacionTests.
            nameof(LecturaVeredictosTecPorAsignacion),
            // Posterior (SQL08): parte de EndureceFuncionesDefinerInbound.IngresosEndurecida (por participación) y solo añade
            // el tope de 92 días inclusivos y el descarte de fechas infinitas; lo fija la prueba de abajo.
            nameof(AcotaLecturasYReferenciaInbound),
            // Posterior (A-4): parte de AlineaCierreRealLecturasInboundConAptitud.CredencialesAlineada (por participación) y
            // solo añade la exclusión de los Centros de baja; lo fija la prueba de abajo.
            nameof(ExcluyeCentrosDeBajaDelCarneTec),
            nameof(ContratosPorParticipacionYEquivalenciasSinTiposArchivadosTec),
            // Posterior (IN-48): parte de las últimas definiciones por participación y solo añade el corte a los
            // veredictos y sus dos columnas a los requerimientos; lo fija la prueba de abajo.
            nameof(AnadeTratamientoRequisitosReingresoInbound),
            nameof(RestringeNoAplicaALasAsignacionesDelContratoTec),
            nameof(RevisionRequisitoPorAltaTec),
            nameof(VeredictosTecPorNivel),
            // Parte de ExcluyeCentrosDeBajaDelCarneTec, por Participación. Solo coteja la identidad y exige evidencia Aceptada.
            nameof(ContrastaIdentidadCredencialAcceso),
            // Parte de ContrastaIdentidadCredencialAcceso y solo añade el filtro de la Empresa que emplea; lo fija la prueba de abajo.
            nameof(LimitaAccesoALaParticipacionDeLaEmpleadora));
    }

    [Fact]
    public void La_revision_de_cada_nivel_conserva_los_filtros_de_la_evidencia_y_el_propietario()
    {
        var migracion = new VeredictosTecPorNivel();
        const string firma = "public.app_inbound_tec_veredictos()";
        var anterior = new AnadeTratamientoRequisitosReingresoInbound().UpOperations
            .OfType<SqlOperation>().Select(o => o.Sql.ReplaceLineEndings("\n"))
            .Single(s => s.StartsWith("CREATE OR REPLACE FUNCTION " + firma, StringComparison.Ordinal));
        var arriba = SqlDe(migracion.UpOperations).Single();
        const string nueva = "public.app_inbound_tec_veredictos_v2()";
        var abajo = SqlDe(migracion.DownOperations);
        abajo.Single(s => s.Contains(nueva, StringComparison.Ordinal)).Should().Be("DROP FUNCTION " + nueva + ";");
        abajo.Should().NotContain(s => s.Contains(firma, StringComparison.Ordinal));
        arriba.Should().Contain("pg_get_userbyid(p.proowner)")
            .And.Contain("'" + firma + "'::regprocedure")
            .And.NotContain("FUNCTION " + firma)
            .And.Contain("CREATE FUNCTION " + nueva)
            .And.Contain("ALTER FUNCTION " + nueva + " OWNER TO %I")
            .And.Contain("REVOKE ALL ON FUNCTION " + nueva + " FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION " + nueva + " TO cae_app_runtime;");
        var desde = anterior.IndexOf("FROM public.\"EvidenciasInbound\" e", StringComparison.Ordinal);
        arriba.Should().Contain(anterior[desde..]).And.Contain("public.app_inbound_tec_requerimientos()")
            .And.Contain("d.\"Estado\" = 'Materializado'").And.Contain("s.\"TenantOrigenId\" = v_tec")
            .And.NotContain("d.\"MotivoRechazo\"").And.NotContain("d.\"RegistradoPorUsuarioId\"");
    }

    [Fact]
    public void La_revision_por_alta_solo_sustituye_la_fuente_del_requisito_sin_ampliar_la_lectura_del_Tenant_Tec()
    {
        var migracion = new RevisionRequisitoPorAltaTec();
        const string inicio = "CREATE OR REPLACE FUNCTION public.app_inbound_tec_requerimientos()";
        var anterior = SqlDe(new RestringeNoAplicaALasAsignacionesDelContratoTec().UpOperations).Single();
        var arriba = SqlDe(migracion.UpOperations).Single(s => s.StartsWith(inicio, StringComparison.Ordinal));
        var abajo = SqlDe(migracion.DownOperations).Single(s => s.StartsWith(inicio, StringComparison.Ordinal));
        abajo.Should().Be(anterior);
        const string entrada = "JOIN public.\"RequisitosPlantilla\"";
        const string salida = "JOIN public.\"TiposDocumento\" td ON td.\"TenantId\" = r.\"TenantId\"";
        var desde = anterior.IndexOf(entrada, StringComparison.Ordinal);
        var hasta = anterior.IndexOf(salida, desde, StringComparison.Ordinal);
        arriba.Should().StartWith(anterior[..desde]).And.EndWith(anterior[hasta..]);
        var fuente = arriba[desde..arriba.IndexOf(salida, desde, StringComparison.Ordinal)];
        fuente.Should().Contain("vigente.\"TenantId\" = p.\"TenantId\" AND vigente.\"PlantillaId\" = p.\"Id\" AND vigente.\"Activo\"")
            .And.Contain(">= c.\"OrdenAltaRequisitos\"").And.Contain("ORDER BY ed.posicion LIMIT 1");
    }

    [Fact]
    public void El_No_aplica_individual_solo_anade_el_filtro_de_asignacion_y_su_Down_restaura_el_reingreso()
    {
        var migracion = new RestringeNoAplicaALasAsignacionesDelContratoTec();
        const string inicio = "CREATE FUNCTION public.app_inbound_tec_requerimientos()";
        var bloque = new AnadeTratamientoRequisitosReingresoInbound().UpOperations.OfType<SqlOperation>()
            .Single(o => o.Sql.Contains(inicio, StringComparison.Ordinal)).Sql.ReplaceLineEndings("\n");
        const string reemplazo = "CREATE OR REPLACE FUNCTION public.app_inbound_tec_requerimientos()";
        const string cierre = "\nEND;\n$$;";
        var cuerpo = bloque.IndexOf(inicio, StringComparison.Ordinal) + inicio.Length;
        var fin = bloque.IndexOf(cierre, cuerpo, StringComparison.Ordinal) + cierre.Length;
        var anterior = reemplazo + bloque[cuerpo..fin];
        const string trabajador = """AND t."AnonimizadoEnUtc" IS NULL""";
        var filtro = """

                                AND EXISTS (
                                    SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                                     WHERE a."TenantId" = v_tec AND a."TrabajadorId" = t."Id"
                                       AND a."TenantTceId" = c."TenantId" AND a."ContratoAccesoId" = c."Id"
                                       AND a."CentroId" = c."CentroId" AND a."RetiradaEnUtc" IS NULL
                                       AND a."Estado" IN ('PendienteDeConfirmar', 'Confirmada'))
            """.ReplaceLineEndings("\n");
        var up = SqlDe(migracion.UpOperations).Single();
        var down = SqlDe(migracion.DownOperations).Single();
        foreach (var sql in new[] { up, down })
        {
            sql.Should().StartWith(reemplazo).And.EndWith(cierre)
                .And.NotMatchRegex(@"(?i)\b(DROP|GRANT|REVOKE|ALTER|DO)\b|\$migracion\$");
        }
        Regex.Matches(up, Regex.Escape(trabajador + filtro)).Should().ContainSingle();
        up.Replace(trabajador + filtro, trabajador, StringComparison.Ordinal).Should().Be(anterior);
        down.Should().Be(anterior);
    }

    [Fact]
    public void Contratos_vinculados_solo_cambia_el_filtro_y_el_reloj_y_su_Down_restaura_la_funcion_original()
    {
        var migracion = new ContratosPorParticipacionYEquivalenciasSinTiposArchivadosTec();
        var subidas = SqlDe(migracion.UpOperations);
        var bajadas = SqlDe(migracion.DownOperations);
        subidas.Should().HaveCount(2);
        bajadas.Should().HaveCount(2);
        var up = subidas[0];
        var down = bajadas[1];

        var bloque = AnadeAsignacionYCorteLecturaInbound.FuncionesTec;
        var anterior = bloque[..bloque.IndexOf("REVOKE ALL ON FUNCTION ", StringComparison.Ordinal)].TrimEnd();
        anterior.Should().StartWith("CREATE FUNCTION public.app_inbound_tec_contratos_vinculados()");
        down.Should().Be(anterior.Replace("CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ", StringComparison.Ordinal));

        const string reloj = "\n    v_hoy date := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;";
        up.Should().Contain("v_tec uuid;" + reloj).And.NotContain("c.\"TenantContratistaId\"");
        const string visible = LecturaInboundPorParticipacion.ParticipacionVisibleDelTenantTec;
        Plano(visible).Should().Be(Plano(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)
            .Replace(" AND pa.\"FechaAlta\" <= v_hoy", "", StringComparison.Ordinal),
            "solo la lista permite preparar y decidir antes del alta, con el mismo límite de retirada que D3");
        Regex.Matches(up, Regex.Escape(visible)).Should().ContainSingle();
        up.Replace(reloj, "", StringComparison.Ordinal)
            .Replace(visible, LecturaInboundPorParticipacion.FiltroPorContrato, StringComparison.Ordinal)
            .Should().Be(down, "la firma, las columnas, las guardas, la línea Inbound y el resto de la función se conservan");
    }

    [Fact]
    public void Requerimientos_solo_descarta_equivalencias_con_tipos_archivados_y_su_Down_restaura_la_ultima_definicion()
    {
        var migracion = new ContratosPorParticipacionYEquivalenciasSinTiposArchivadosTec();
        var up = SqlDe(migracion.UpOperations).Last();
        var down = SqlDe(migracion.DownOperations).First();
        var bloque = AnadeLecturaPerfilesDelContratoInbound.RequerimientosTecSinTrabajadoresRetirados;
        var inicio = bloque.IndexOf("CREATE FUNCTION public.app_inbound_tec_requerimientos()", StringComparison.Ordinal);
        var fin = bloque.IndexOf("REVOKE ALL ON FUNCTION ", StringComparison.Ordinal);
        down.Should().Be(bloque[inicio..fin].TrimEnd().Replace("CREATE FUNCTION ", "CREATE OR REPLACE FUNCTION ", StringComparison.Ordinal));

        const string filtro = " AND NOT tq.\"Archivado\" AND NOT td.\"Archivado\"";
        up.Should().Contain("eq.\"TipoDocumentoId\" <> r.\"TipoDocumentoId\"" + filtro)
            .And.NotContain(LecturaInboundPorParticipacion.FiltroPorContrato);
        Regex.Matches(up, Regex.Escape(filtro)).Should().ContainSingle();
        Regex.Matches(up, Regex.Escape(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)).Should().ContainSingle();
        up.Replace(filtro, "", StringComparison.Ordinal).Should().Be(down);
    }

    [Fact]
    public void El_reingreso_solo_anade_el_corte_a_veredictos_y_requerimientos_y_su_Down_restaura_ambas_funciones()
    {
        var migracion = new AnadeTratamientoRequisitosReingresoInbound();
        var filtro = LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec.ReplaceLineEndings("\n");

        static string Funcion(IReadOnlyList<MigrationOperation> operaciones, string nombre) =>
            operaciones.OfType<SqlOperation>().Select(o => o.Sql.ReplaceLineEndings("\n"))
                .Where(sql => sql.Contains(nombre, StringComparison.Ordinal)).Should().ContainSingle().Subject;

        static string SinAnadido(string sql, string ancla, string anadido)
        {
            Regex.Matches(sql, Regex.Escape(ancla + anadido)).Should().ContainSingle();
            return sql.Replace(ancla + anadido, ancla, StringComparison.Ordinal);
        }

        // La firma de los veredictos no cambia: CREATE OR REPLACE conserva los privilegios.
        const string veredictos = "public.app_inbound_tec_veredictos()";
        var veredictosAnteriores = LecturaInboundPorParticipacion.PorContrato(LecturaVeredictosTecPorAsignacion.CreaFuncionVeredictosTec
            .ReplaceLineEndings("\n").Replace($"DROP FUNCTION {veredictos};\n", "", StringComparison.Ordinal));
        var corte = """

                                      AND (pa."CorteRequisitosEnUtc" IS NULL OR e."SubidoEnUtc" > pa."CorteRequisitosEnUtc")
                                      AND (e."SubidoEnUtc" IS NOT NULL OR NOT EXISTS (
                                          SELECT 1 FROM public."EvidenciasInbound" r
                                           WHERE r."TenantId" = e."TenantId" AND r."ContratoAccesoId" = e."ContratoAccesoId"
                                             AND r."TenantOrigenId" = e."TenantOrigenId" AND r."DocumentoOrigenId" = e."DocumentoOrigenId"
                                             AND r."EsRevalidacionPorCorte"))
            """.ReplaceLineEndings("\n");
        var sinCorte = SinAnadido(Funcion(migracion.UpOperations, veredictos), """pa."TenantContratistaId" = v_tec""", corte);
        Regex.Matches(sinCorte, Regex.Escape(filtro)).Should().ContainSingle();
        sinCorte.Should().Be(veredictosAnteriores);
        Funcion(migracion.DownOperations, veredictos).Should().Be(veredictosAnteriores);

        // Al cambiar el retorno de los requerimientos, ambos sentidos recrean la función y restituyen los permisos.
        const string requerimientos = "public.app_inbound_tec_requerimientos()";
        var requerimientosAnteriores = Funcion(new ContratosPorParticipacionYEquivalenciasSinTiposArchivadosTec().UpOperations, requerimientos)
            .Replace("CREATE OR REPLACE FUNCTION ", "CREATE FUNCTION ", StringComparison.Ordinal);
        var restaurada = $$"""
            DO $migracion$
            DECLARE
                v_propietario name;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT v_propietario
                  FROM pg_catalog.pg_proc p WHERE p.oid = '{{requerimientos}}'::regprocedure;
                DROP FUNCTION {{requerimientos}};
                {{requerimientosAnteriores}}
                REVOKE ALL ON FUNCTION {{requerimientos}} FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
                GRANT EXECUTE ON FUNCTION {{requerimientos}} TO cae_app_runtime;
                EXECUTE pg_catalog.format('ALTER FUNCTION {{requerimientos}} OWNER TO %I', v_propietario);
            END;
            $migracion$;
            """.ReplaceLineEndings("\n");
        var up = Funcion(migracion.UpOperations, requerimientos);
        Regex.Matches(up, Regex.Escape(filtro)).Should().ContainSingle();
        var participacion = filtro.Replace("EXISTS (SELECT 1", "(SELECT pa", StringComparison.Ordinal);
        var sinReingreso = SinAnadido(up, "SELECT c.*", $", {participacion} AS participacion");
        sinReingreso = SinAnadido(sinReingreso, "\"TiposEquivalentesNombres\" text[]",
            ", \"TratamientoReingreso\" text, \"ReingresoEnUtc\" timestamptz");
        const string columnas = ", COALESCE((c.participacion).\"TratamientoCorte\", (c.participacion).\"TratamientoReingreso\")::text"
            + ", COALESCE((c.participacion).\"CorteRequisitosEnUtc\", (c.participacion).\"ReingresoEnUtc\")";
        sinReingreso = SinAnadido(sinReingreso, "'{}'::text[])", columnas);
        sinReingreso = SinAnadido(sinReingreso, "'{}'::uuid[], '{}'::text[]", columnas);
        sinReingreso.Should().Be(restaurada);
        Funcion(migracion.DownOperations, requerimientos).Should().Be(restaurada);
    }

    [Fact]
    public void El_carne_sin_Centros_de_baja_parte_del_texto_por_participacion_y_solo_anade_ese_filtro()
    {
        var migracion = new ExcluyeCentrosDeBajaDelCarneTec();
        var up = migracion.UpOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Subject.Sql;
        var down = migracion.DownOperations.Should().ContainSingle().Which.Should().BeOfType<SqlOperation>().Subject.Sql;

        down.Should().Be(AlineaCierreRealLecturasInboundConAptitud.CredencialesAlineada, "la última definición anterior del carné");
        down.Should().StartWith("CREATE OR REPLACE FUNCTION public.app_inbound_tec_credenciales(",
            "CREATE OR REPLACE conserva propietario y privilegios; un DROP los borraría");
        Plano(up).Should().NotContain(Plano(LecturaInboundPorParticipacion.FiltroPorContrato));
        Regex.Matches(Plano(up), Regex.Escape(Plano(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)))
            .Should().ContainSingle();

        const string filtro = " AND NOT ce.\"EstaEliminado\"";
        Regex.Matches(up, Regex.Escape(filtro)).Should().ContainSingle();
        up.Replace(filtro, "", StringComparison.Ordinal).Should().Be(down, "fuera del filtro, la función es la misma");
        up.Should().Contain(
            "JOIN public.\"Centros\" ce ON ce.\"TenantId\" = c.\"TenantId\" AND ce.\"Id\" = c.\"CentroId\"" + filtro,
            "en la unión excluye el Centro siempre; dentro de otra condición, un contrato con fecha de fin podría saltárselo");
    }

    [Fact]
    public void El_carne_parte_de_la_ultima_lectura_por_participacion_y_solo_anade_el_cotejo_de_identidad()
    {
        var anterior = SqlDe(new ExcluyeCentrosDeBajaDelCarneTec().UpOperations).Single();
        var migracion = new ContrastaIdentidadCredencialAcceso();
        var up = SqlDe(migracion.UpOperations);
        var down = SqlDe(migracion.DownOperations);
        down.Should().Equal("DROP FUNCTION IF EXISTS public.app_inbound_tce_coteja_salida(uuid, uuid, integer, boolean);",
            "DROP FUNCTION IF EXISTS public.app_inbound_tce_coteja_identidad(uuid, uuid, uuid, uuid);", anterior);
        up.Should().HaveCount(3);
        Plano(up[2]).Should().Contain("IF p_bloquear THEN").And.Contain("FOR SHARE OF t")
            .And.Contain("public.app_ctx_tenant_id()").And.Contain("RETURN COALESCE(coincide, false)");
        var funcion = Plano(up[1]);
        funcion.Should().StartWith("CREATE FUNCTION public.app_inbound_tce_coteja_identidad(p_tec uuid, p_centro uuid, p_trabajador uuid, p_evidencia uuid)");
        var ramas = funcion.Split("ELSIF NOT pg_catalog.current_setting('transaction_read_only')::boolean THEN", StringSplitOptions.None);
        ramas.Should().HaveCount(2);
        ramas[0].Should().Contain("IF p_evidencia IS NULL THEN RETURN QUERY").And.NotContain("FOR SHARE");
        ramas[1].Should().Contain("AND e.\"Id\" = p_evidencia FOR SHARE").And.Contain("FOR SHARE OF t");
        foreach (var rama in ramas)
        {
            Regex.Matches(rama, @"FROM public\.app_inbound_tce_asignaciones_confirmadas\(").Should().ContainSingle();
            rama.Should().Contain("FROM public.app_inbound_tce_asignaciones_confirmadas(p_tec, p_centro, p_trabajador) a");
        }
        var carne = up[0];
        Regex.Matches(Plano(carne), Regex.Escape(Plano(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)))
            .Should().ContainSingle();
        const string inicio = "(cr.\"Estado\" = 'Emitida' AND ";
        const string fin = ") AS disponible";
        var desde = carne.IndexOf(inicio, StringComparison.Ordinal) + inicio.Length;
        var hasta = carne.IndexOf(fin, desde, StringComparison.Ordinal);
        var cotejo = carne[desde..hasta];
        Plano(cotejo).Should().StartWith(
            "EXISTS ( SELECT 1 FROM public.\"Trabajadores\" t WHERE t.\"TenantId\" = v_tec AND t.\"Id\" = cr.\"TrabajadorOrigenId\"" +
            " AND NOT t.\"EstaEliminado\" AND t.\"AnonimizadoEnUtc\" IS NULL AND ")
            .And.Contain("t.\"Dni\"").And.Contain("cr.\"SujetoDocumentoIdentidad\"");
        carne.Should().Be(anterior
            .Replace("(cr.\"Estado\" = 'Emitida') AS disponible", inicio + cotejo + fin, StringComparison.Ordinal)
            .Replace("AND NOT e.\"EstaEliminado\")", "AND e.\"Estado\" = 'Aceptada' AND NOT e.\"EstaEliminado\")", StringComparison.Ordinal));
    }

    [Fact]
    public void El_carne_por_Empresa_empleadora_parte_del_cotejo_de_identidad_y_solo_anade_un_filtro()
    {
        const string cabecera = "CREATE OR REPLACE FUNCTION public.app_inbound_tec_credenciales(";
        var anterior = SqlDe(new ContrastaIdentidadCredencialAcceso().UpOperations)[0].ReplaceLineEndings("\n");
        var migracion = new LimitaAccesoALaParticipacionDeLaEmpleadora();
        var up = SqlDe(migracion.UpOperations).Single(s => s.StartsWith(cabecera, StringComparison.Ordinal)).ReplaceLineEndings("\n");
        var down = SqlDe(migracion.DownOperations).Single(s => s.StartsWith(cabecera, StringComparison.Ordinal)).ReplaceLineEndings("\n");
        down.Should().Be(anterior, "el Down devuelve la última definición anterior del carné");

        // Lo añadido es un solo tramo, y es una condición más: quitarlo devuelve el texto anterior.
        var desde = up.IndexOf("AND NOT COALESCE((", StringComparison.Ordinal);
        desde.Should().BePositive();
        var anadido = up.Substring(desde, up.Length - anterior.Length);
        up.Remove(desde, anadido.Length).Should().Be(anterior, "fuera del filtro, la función es la misma");
        Plano(anadido).Should().StartWith("AND NOT COALESCE((").And.EndWith("), false)")
            .And.Contain("pa.\"TenantId\" = c.\"TenantId\" AND pa.\"ContratoAccesoId\" = c.\"Id\" AND NOT pa.\"EstaEliminado\"")
            .And.Contain("t.\"TenantId\" = v_tec AND t.\"Id\" = v.\"TrabajadorOrigenId\"");
        Regex.Matches(Plano(up), Regex.Escape(Plano(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)))
            .Should().ContainSingle("la Participación vigente del Tenant TEC se sigue exigiendo aparte");
    }

    [Fact]
    public void El_tope_de_92_dias_de_los_ingresos_parte_del_texto_por_participacion_y_su_Down_vuelve_al_endurecido()
    {
        var migracion = new AcotaLecturasYReferenciaInbound();
        migracion.UpOperations.Should().AllBeOfType<SqlOperation>("solo SQL: ni columnas, ni índices, ni políticas");
        migracion.DownOperations.Should().AllBeOfType<SqlOperation>();

        static string DeLosIngresos(IEnumerable<MigrationOperation> operaciones) =>
            operaciones.OfType<SqlOperation>().Select(o => o.Sql)
                .Where(s => s.Contains("app_inbound_tec_ingresos", StringComparison.Ordinal)).Should().ContainSingle().Subject;
        var up = DeLosIngresos(migracion.UpOperations);
        var down = DeLosIngresos(migracion.DownOperations);

        foreach (var sql in new[] { up, down })
        {
            sql.Should().StartWith("CREATE OR REPLACE FUNCTION public.app_inbound_tec_ingresos(",
                "CREATE OR REPLACE conserva propietario y privilegios; un DROP los borraría");
            // IngresosEndurecida normaliza los saltos de línea a LF; las constantes de origen siguen los del checkout.
            Plano(sql).Should().NotContain(Plano(LecturaInboundPorParticipacion.FiltroPorContrato));
            Regex.Matches(Plano(sql), Regex.Escape(Plano(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)))
                .Should().ContainSingle();
        }

        down.Should().Be(EndureceFuncionesDefinerInbound.IngresosEndurecida, "la última definición anterior de los ingresos");
        const string tope = "OR p_hasta < p_desde OR NOT pg_catalog.isfinite(p_desde) OR NOT pg_catalog.isfinite(p_hasta) THEN"
            + " RETURN; END IF; IF p_hasta - p_desde >= 92 THEN";
        Regex.Matches(Plano(up), Regex.Escape(tope)).Should().ContainSingle("92 días contando ambos extremos, como ObtenerIngresosTecQuery");
        Plano(up).Replace(tope, "OR p_hasta < p_desde THEN", StringComparison.Ordinal)
            .Should().Be(Plano(down), "fuera del tope, el cuerpo es el mismo");
    }

    [Fact]
    public void Las_redefiniciones_posteriores_de_los_requerimientos_filtran_por_participacion_tambien_en_su_Down()
    {
        // B-15b y el segundo corte de X-2 redefinen app_inbound_tec_requerimientos() después de IN-44, parte 2b3: si partieran
        // del filtro por contrato, el Tenant TEC volvería a leer contratos en los que ya no participa. En el segundo corte las
        // dos ramas (plantilla e «Incluir») parten del mismo CTE de contratos, así que el filtro sigue saliendo una vez.
        foreach (var migracion in new Migration[]
                 {
                     new AlineaLecturaRequerimientosTecConCapas(), new LecturaRequerimientosTecConInclusionesYEquivalencias(),
                     new RetirarConFechaAjustesYActividadesContrato(), new AnadeLecturaPerfilesDelContratoInbound(),
                 })
        {
            // B15b-5 trae además las sentencias de sus dos tablas: cuenta la única que toca la función.
            static string DeLaFuncion(List<string> sql) =>
                sql.Where(s => s.Contains("app_inbound_tec_requerimientos", StringComparison.Ordinal)).Should().ContainSingle().Subject;
            var up = DeLaFuncion(SqlDeLaRedefinicion(migracion, migracion.UpOperations));
            var down = DeLaFuncion(SqlDeLaRedefinicion(migracion, migracion.DownOperations));

            foreach (var sql in new[] { up, down })
            {
                sql.Should().NotContain(LecturaInboundPorParticipacion.FiltroPorContrato, migracion.GetType().Name);
                Regex.Matches(sql, Regex.Escape(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)).Should().ContainSingle();
                sql.Should().Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_requerimientos() TO cae_app_runtime",
                    "el DROP borra los privilegios y hay que volver a darlos");
            }
        }
        // El texto exacto de los Down lo fija LecturaRequerimientosTecTests.
    }

    [Fact]
    public void El_Down_devuelve_las_cinco_funciones_al_texto_anterior()
    {
        Down.Should().HaveCount(5);
        Down.Take(4).Should().Equal(LecturaInboundPorParticipacion.LecturasInversas.Select(LecturaInboundPorParticipacion.PorContrato),
            "primero las lecturas inversas, que dejan de leer la participación");
        Down[4].Should().Be(LecturaInboundPorParticipacion.AuxiliarPorContrato);

        var delReloj = new GateInboundConRelojDeEvaluacion().UpOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql;
        Plano(LecturaInboundPorParticipacion.AuxiliarPorContrato).Should().Be(Plano(delReloj),
            "la auxiliar anterior es la que dejó la migración del reloj de evaluación");
    }
}
