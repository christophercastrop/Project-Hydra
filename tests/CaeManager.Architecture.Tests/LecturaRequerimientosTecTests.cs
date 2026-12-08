using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La lectura inversa X-2 de la demo Inbound (<c>app_inbound_tec_requerimientos()</c>) sin base de datos: el texto de la
/// definición de <see cref="RetirarConFechaAjustesYActividadesContrato"/> (B15b-5, sobre el segundo corte de X-2; la vigente es
/// la suya con el filtro del Trabajador del «No aplica» de <see cref="AnadeLecturaPerfilesDelContratoInbound"/>) que una
/// revisión podría romper sin ponerla en rojo en local. El comportamiento bajo <c>cae_app_runtime</c> lo miden
/// <c>RequerimientosTecBajoRuntimeTests</c>, <c>RequerimientosTecPorCapasBajoRuntimeTests</c> y
/// <c>RequerimientosTecParidadConResolucionPorCapasTests</c> en la suite de integración (solo en CI).
/// </summary>
public class LecturaRequerimientosTecTests
{
    private static string Up => DeLaFuncion(new RetirarConFechaAjustesYActividadesContrato().UpOperations);

    private static string Down => DeLaFuncion(new RetirarConFechaAjustesYActividadesContrato().DownOperations);

    /// <summary>La única sentencia de la migración que toca la función: B15b-5 trae además las de sus dos tablas.</summary>
    private static string DeLaFuncion(IReadOnlyList<MigrationOperation> operaciones) => operaciones.OfType<SqlOperation>()
        .Where(o => o.Sql.Contains("app_inbound_tec_requerimientos", StringComparison.Ordinal))
        .Should().ContainSingle().Subject.Sql;

    private static string Cuerpo
    {
        get
        {
            var inicio = Up.IndexOf("CREATE FUNCTION public.app_inbound_tec_requerimientos()", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return Up[inicio..Up.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        }
    }

    [Fact]
    public void Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        Up.Should().StartWith("DROP FUNCTION public.app_inbound_tec_requerimientos();", "la firma de salida cambia y CREATE OR REPLACE no puede");
        Cuerpo.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Up.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_tec_requerimientos() FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_requerimientos() TO cae_app_runtime;");
        Regex.Matches(Up, @"GRANT\s").Should().ContainSingle("ningún otro rol recibe nada");
    }

    [Fact]
    public void Down_vuelve_a_la_definicion_por_capas_anterior_con_sus_permisos()
    {
        // B15b-5 vuelve exactamente a la del segundo corte de X-2, y la X-2 a la que dejó AlineaLecturaRequerimientosTecConCapas
        // (primer corte de B-15b); las dos borran la función y la vuelven a crear.
        Down.Should().Be(LecturaRequerimientosTecConInclusionesYEquivalencias.RedefineFuncionRequerimientosTec);
        Down.Should().StartWith("DROP FUNCTION public.app_inbound_tec_requerimientos();")
            .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tec_requerimientos() TO cae_app_runtime;");
        new LecturaRequerimientosTecConInclusionesYEquivalencias().DownOperations.OfType<SqlOperation>().Should().ContainSingle()
            .Subject.Sql.Should().Be(AlineaLecturaRequerimientosTecConCapas.RedefineFuncionRequerimientosTec);

        // Y el de B-15b sigue volviendo a la que dejó LecturaInboundPorParticipacion: el texto de AnadeLecturaRequerimientosTec
        // con el filtro por participación.
        new AlineaLecturaRequerimientosTecConCapas().DownOperations.OfType<SqlOperation>().Should().ContainSingle().Subject.Sql
            .Should().Be("DROP FUNCTION public.app_inbound_tec_requerimientos();\n" + AnadeLecturaRequerimientosTec.CreaFuncionRequerimientosTec
                .Replace(LecturaInboundPorParticipacion.FiltroPorContrato, LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec, StringComparison.Ordinal));
    }

    [Fact]
    public void Un_Incluir_sale_si_es_del_contrato_vigente_hoy_y_sin_borrar_con_la_capa_de_exigencia_del_contrato()
    {
        // Las dos ramas (niveles de plantilla e «Incluir») parten de los mismos contratos: el filtro de contratos se escribe una
        // vez, en el CTE, y ninguna rama vuelve a leer ContratosAcceso.
        Regex.Matches(Cuerpo, Regex.Escape("FROM public.\"ContratosAcceso\" c")).Should().ContainSingle();
        Regex.Matches(Cuerpo, @"\bFROM c\b").Should().HaveCount(2);
        Regex.Matches(Cuerpo, @"\bUNION ALL\b").Should().ContainSingle();
        Cuerpo.Should().Contain("ON ai.\"TenantId\" = c.\"TenantId\" AND ai.\"ContratoAccesoId\" = c.\"Id\"")
            .And.Contain("WHERE ai.\"Clase\" = 'Incluir' AND ai.\"TipoDocumentoId\" IS NOT NULL AND ai.\"Entidad\" IS NOT NULL")
            .And.Contain("AND NOT ai.\"EstaEliminado\"")
            .And.Contain("AND ai.\"VigenteDesde\" <= v_hoy AND (ai.\"VigenteHasta\" IS NULL OR v_hoy <= ai.\"VigenteHasta\")")
            .And.Contain("'ExigenciaContrato'::text")
            // Falla cerrado como NivelIncluido: sin modo, «Lo pone el documento»; sin bloqueo, bloquea.
            .And.Contain("COALESCE(ai.\"ModoVigencia\"::text, 'LaPoneElDocumento')")
            .And.Contain("COALESCE(ai.\"BloqueaAcceso\", true)");
    }

    [Fact]
    public void Las_equivalencias_salen_como_nombres_y_solo_las_activas_sin_borrar_del_propio_requisito()
    {
        Cuerpo.Should().Contain("FROM public.\"EquivalenciasDocumentales\" eq")
            .And.Contain("JOIN public.\"TiposDocumento\" tq ON tq.\"TenantId\" = eq.\"TenantId\" AND tq.\"Id\" = eq.\"TipoDocumentoId\"")
            .And.Contain("WHERE eq.\"TenantId\" = r.\"TenantId\" AND eq.\"RequisitoId\" = r.\"Id\" AND eq.\"Activa\" AND NOT eq.\"EstaEliminado\"")
            .And.Contain("AND eq.\"TipoDocumentoId\" <> r.\"TipoDocumentoId\"");
        Regex.Matches(Cuerpo, Regex.Escape("\"EquivalenciasDocumentales\"")).Should().ContainSingle("el «Incluir» no tiene equivalencias");
    }

    [Fact]
    public void Sin_propietario_que_evite_la_RLS_falla_cerrada_y_sin_contexto_firmado_lanza_42501_antes_de_leer()
    {
        // El mismo orden que FalloCerradoLecturaInbound dejó en las vecinas: la guardia del propietario va la primera.
        var inicio = Cuerpo.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
        Cuerpo[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles");
        var guardia = Cuerpo.IndexOf("WHERE rolname = current_user AND (rolsuper OR rolbypassrls)", StringComparison.Ordinal);
        var contexto = Cuerpo.IndexOf("IF NOT COALESCE(public.app_ctx_valido(), false) OR public.app_ctx_tenant_id() IS NULL OR public.app_ctx_usuario_id() IS NULL THEN", StringComparison.Ordinal);
        var lectura = Cuerpo.IndexOf("RETURN QUERY", StringComparison.Ordinal);

        Cuerpo.Should().Contain("no evita la RLS").And.Contain("USING ERRCODE = '42501'");
        guardia.Should().BeGreaterThan(-1);
        contexto.Should().BeGreaterThan(guardia);
        lectura.Should().BeGreaterThan(contexto, "nada se lee antes de las dos comprobaciones");
    }

    [Fact]
    public void El_Tenant_TEC_sale_del_contexto_firmado_y_nunca_de_un_parametro_ni_de_la_GUC()
    {
        Cuerpo.Should().Contain("v_tec := public.app_ctx_tenant_id();")
            .And.Contain("WHERE " + LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec)
            .And.NotContain(LecturaInboundPorParticipacion.FiltroPorContrato, "el Tenant TEC sale de su participación vigente (IN-44, parte 2b3)")
            .And.NotContain("current_setting(");
    }

    [Fact]
    public void Solo_contratos_activos_y_con_la_linea_Inbound_vigente_del_Tenant_TCE()
    {
        Cuerpo.Should().Contain("AND c.\"Estado\" = 'Activo'")
            .And.Contain("AND c.\"FechaCierreReal\" IS NULL")
            .And.Contain("AND NOT c.\"EstaEliminado\"")
            .And.Contain("WHERE pc.\"TenantId\" = c.\"TenantId\" AND pc.\"Linea\" = 'Inbound'")
            .And.Contain("AND pc.\"Estado\" = 'Vigente' AND NOT pc.\"EstaEliminado\"")
            .And.Contain("AND pc.\"VigenteDesdeUtc\" <= pg_catalog.clock_timestamp())");
    }

    [Fact]
    public void Solo_contratos_dentro_de_sus_fechas_el_dia_de_negocio_con_los_bordes_incluidos()
    {
        // El criterio de ContratoAcceso.VigenteEn sobre las fechas (opción C), con el día de negocio de las vecinas app_inbound_*.
        Cuerpo.Should().Contain("v_hoy := (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date;")
            .And.Contain("AND c.\"FechaInicio\" <= v_hoy")
            .And.Contain("AND (c.\"FechaFin\" IS NULL OR v_hoy <= c.\"FechaFin\")")
            .And.NotContain("CURRENT_DATE").And.NotContain("current_date");
    }

    [Fact]
    public void Las_capas_son_las_de_la_aptitud_del_Tenant_TCE_y_solo_las_de_ese_contrato()
    {
        // B-15b: las de EvaluadorAptitudInbound.CapasPorContratoAsync. Las Actividades y los riesgos son los del propio
        // contrato, y un riesgo solo suma Validado (CA-4).
        Cuerpo.Should().Contain("(p.\"Tipo\" = 'DeCentro' AND p.\"CentroId\" = c.\"CentroId\")")
            .And.Contain("(p.\"Tipo\" = 'ExigenciasClienteEmpresarial' AND p.\"ClienteEmpresarialId\" = c.\"ClienteEmpresarialId\")")
            .And.Contain("AND p.\"Activa\" AND NOT p.\"EstaEliminado\"")
            .And.Contain("r.\"PlantillaId\" = p.\"Id\" AND r.\"Activo\"")
            .And.Contain("WHERE ac.\"TenantId\" = c.\"TenantId\" AND ac.\"ContratoAccesoId\" = c.\"Id\"")
            .And.Contain("AND ac.\"ActividadId\" = p.\"ActividadId\" AND NOT ac.\"EstaEliminado\"")
            .And.Contain("WHERE rc.\"TenantId\" = c.\"TenantId\" AND rc.\"ContratoAccesoId\" = c.\"Id\"")
            .And.Contain("AND rc.\"RiesgoId\" = p.\"RiesgoId\" AND rc.\"Validado\" AND NOT rc.\"EstaEliminado\"");
    }

    [Fact]
    public void B15b5_una_Actividad_cuenta_si_esta_vigente_hoy_y_sin_anular_y_un_ajuste_si_no_esta_anulado()
    {
        // Lo único que cambia respecto a la X-2: sin los tres fragmentos de B15b-5, el texto es el suyo (salvo espacios).
        static string Plano(string sql) => Regex.Replace(sql, @"\s+", " ");
        Plano(Up)
            .Replace(" AND (ac.\"CerradaEnUtc\" IS NULL OR ac.\"VigenteHasta\" IS NOT NULL)"
                     + " AND (ac.\"VigenteDesde\" IS NULL OR ac.\"VigenteDesde\" <= v_hoy)"
                     + " AND (ac.\"VigenteHasta\" IS NULL OR v_hoy <= ac.\"VigenteHasta\")", "", StringComparison.Ordinal)
            .Replace(" AND a.\"AnuladoEnUtc\" IS NULL", "", StringComparison.Ordinal)
            .Replace(" AND ai.\"AnuladoEnUtc\" IS NULL", "", StringComparison.Ordinal)
            .Should().Be(Plano(LecturaRequerimientosTecConInclusionesYEquivalencias.RedefineFuncionRequerimientosTec),
                "B15b-5 solo filtra las Actividades por su periodo y su cierre y los ajustes por su anulación");
        Cuerpo.Should().Contain("AND ac.\"ActividadId\" = p.\"ActividadId\" AND NOT ac.\"EstaEliminado\"")
            .And.Contain("AND (ac.\"CerradaEnUtc\" IS NULL OR ac.\"VigenteHasta\" IS NOT NULL)")
            .And.Contain("AND (ac.\"VigenteDesde\" IS NULL OR ac.\"VigenteDesde\" <= v_hoy)")
            .And.Contain("AND (ac.\"VigenteHasta\" IS NULL OR v_hoy <= ac.\"VigenteHasta\")))")
            .And.Contain("AND NOT a.\"EstaEliminado\" AND a.\"AnuladoEnUtc\" IS NULL")
            .And.Contain("AND NOT ai.\"EstaEliminado\" AND ai.\"AnuladoEnUtc\" IS NULL");
    }

    [Fact]
    public void Los_No_aplica_y_los_ajustes_son_del_contrato_vigentes_hoy_y_el_No_aplica_nunca_quita_un_N1()
    {
        Regex.Matches(Cuerpo, Regex.Escape("e.\"ContratoAccesoId\" = c.\"Id\"")).Should().HaveCount(2);
        Regex.Matches(Cuerpo, Regex.Escape("AND e.\"VigenteDesde\" <= v_hoy AND (e.\"VigenteHasta\" IS NULL OR v_hoy <= e.\"VigenteHasta\")"))
            .Should().HaveCount(2);
        Cuerpo.Should().Contain("AND (r.\"NivelOrigen\" = 'N1' OR NOT EXISTS (")
            .And.Contain("CASE WHEN r.\"Entidad\" = 'Trabajador' AND r.\"NivelOrigen\" <> 'N1' THEN")
            .And.Contain("JOIN public.\"Trabajadores\" t ON t.\"TenantId\" = v_tec AND t.\"Id\" = e.\"SujetoId\"")
            .And.Contain("AND a.\"Clase\" = 'Modificar' AND a.\"RequisitoId\" = r.\"Id\" AND NOT a.\"EstaEliminado\"")
            .And.Contain("AND a.\"VigenteDesde\" <= v_hoy AND (a.\"VigenteHasta\" IS NULL OR v_hoy <= a.\"VigenteHasta\")");
    }

    [Fact]
    public void Un_No_aplica_eliminado_no_cuenta_y_solo_el_que_no_nombra_sujeto_quita_la_fila()
    {
        // Las dos lecturas de ExcepcionesRequisito (la que quita la fila y la que reúne los Trabajadores con No aplica) leen
        // solo No aplica sin borrar del propio requisito; solo la que quita la fila exige que no nombre sujeto. Recuento
        // exacto: si una de las dos pierde la cláusula, el recuento baja y esto se pone en rojo.
        // \b delante del alias: «ce."TenantId"» (el JOIN de Centros) no es la tabla de No aplica.
        static int Veces(string texto, string fragmento) => Regex.Matches(texto, @"\b" + Regex.Escape(fragmento)).Count;
        Veces(Cuerpo, "FROM public.\"ExcepcionesRequisito\" e").Should().Be(2);
        Veces(Cuerpo, "e.\"TenantId\" = c.\"TenantId\"").Should().Be(2);
        Veces(Cuerpo, "e.\"RequisitoId\" = r.\"Id\"").Should().Be(2);
        Veces(Cuerpo, "NOT e.\"EstaEliminado\"").Should().Be(2);
        Veces(Cuerpo, "e.\"SujetoId\" IS NULL").Should().Be(1);
        Cuerpo.Should().Contain("AND e.\"RequisitoId\" = r.\"Id\" AND e.\"SujetoId\" IS NULL AND NOT e.\"EstaEliminado\"")
            .And.Contain("AND e.\"RequisitoId\" = r.\"Id\" AND NOT e.\"EstaEliminado\"");
        Veces(Cuerpo, "NOT a.\"EstaEliminado\"").Should().Be(1);
    }

    [Fact]
    public void Ninguna_columna_del_resultado_identifica_a_una_persona_ni_explica_un_ajuste_o_un_No_aplica()
    {
        var columnas = Regex.Match(Cuerpo, @"RETURNS TABLE\((?<columnas>[^)]*)\)").Groups["columnas"].Value;

        Regex.Matches(columnas, "\"(?<nombre>[A-Za-z]+)\"").Select(m => m.Groups["nombre"].Value).Should().Equal(
            "ContratoAccesoId", "TenantTceNombre", "CentroId", "CentroNombre", "ClienteEmpresarialNombre", "RequisitoId",
            "TipoDocumentoId", "TipoDocumentoNombre", "Entidad", "Criterio", "ModoVigencia", "VigenciaMeses", "ToleranciaDias",
            "BloqueaAcceso", "AmbitoDocumento", "CapaPlantilla", "SePideA", "TiposContratacion", "ModoVigenciaAdicional",
            "VigenciaMesesAdicional", "NoAplicaSujetoIds", "TiposEquivalentesNombres");
        Cuerpo.Should().NotContainAny("Usuario", "Gestor", "Email", "Correo", "NombreCompleto", "Ejecutivo", "AspNetUsers",
            "Motivo", "AutorizadoPor", "DocumentoRespaldo", "\"ActividadId\" AS", "\"RiesgoId\" AS", "\"AutorUsuarioId\"");
        // De una equivalencia solo sale el nombre del tipo: ni su id ni el de la equivalencia.
        columnas.Should().NotContain("Origen").And.NotContain("Equivalencia");
    }
}
