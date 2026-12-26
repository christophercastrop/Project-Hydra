using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La lectura de Sistema para el índice de documentos por validar, en el texto que crea la migración. Lo que hace de verdad bajo
/// el runtime lo prueba SubidaDocumentalTecBajoRuntimeTests.Indice (CI).
/// </summary>
public class LecturaIndicePendientesInboundEsquemaTests
{
    private static string Sql => AnadeLecturaIndicePendientesInbound.CreaFuncion;

    private static int Posicion(string texto)
    {
        var posicion = Sql.IndexOf(texto, StringComparison.Ordinal);
        posicion.Should().BeGreaterThanOrEqualTo(0, texto);
        return posicion;
    }

    [Fact]
    public void Las_guardas_van_antes_de_leer_y_el_Tenant_TCE_sale_del_contexto_firmado_de_Sistema()
    {
        Sql.Should().StartWith("CREATE FUNCTION public.app_inbound_documentos_para_indice(p_contrato uuid)\n",
                "el contrato es el único parámetro: ni Tenant ni usuario se pueden pasar")
            .And.Contain("LANGUAGE plpgsql VOLATILE SECURITY DEFINER\n    SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("WHERE x.valido AND x.usuario_id IS NULL")
            .And.Contain("current_setting('app.contexto', true), '|', 6) = 'ambito'");
        var lectura = Posicion("app_inbound_lectura_del_contrato(v_lector, p_contrato, v_hoy)");
        Posicion("rolsuper OR rolbypassrls").Should().BeLessThan(lectura);
        Posicion("ERRCODE = '42501'").Should().BeLessThan(lectura);
        Posicion("ERRCODE = '25000'").Should().BeLessThan(lectura);
    }

    [Fact]
    public void Entrega_solo_lo_que_guarda_el_indice_y_nada_de_salud_ni_del_archivo()
    {
        Sql.Should().Contain("RETURNS TABLE(\"DocumentoId\" uuid, \"TrabajadorId\" uuid, \"TipoDocumentoNombre\" text, \"SubidoUtc\" timestamptz)")
            .And.Contain("td.\"Sensibilidad\" <> 'CategoriaEspecialSalud' AND NOT td.\"SoloConclusionAptitud\"")
            .And.Contain("public.app_inbound_documentos_del_contrato(", "el alcance es el de X-1, llamado y no copiado")
            .And.NotContainAny("ArchivoUrl", "public.\"Trabajadores\"", "\"Dni\"", "FechaEmision", "FechaVencimiento", "EXECUTE pg_catalog.format");
    }

    [Fact]
    public void La_unica_escritura_es_la_traza_del_sistema_en_la_sentencia_que_entrega()
    {
        Regex.Matches(Sql, @"\b(INSERT INTO|UPDATE|DELETE FROM)\b").Should().ContainSingle();
        Posicion("RETURN QUERY").Should().BeLessThan(Posicion("INSERT INTO public.\"AccesosLecturaInbound\""));
        Sql.Should().Contain("v_lector, NULL::uuid, NULL::uuid, NULL::uuid, 'IndicePendientes', pg_catalog.clock_timestamp()");
    }

    [Fact]
    public void Solo_el_rol_de_los_procesos_recibe_EXECUTE()
    {
        Sql.Should().Contain("REVOKE ALL ON FUNCTION public.app_inbound_documentos_para_indice(uuid) FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.EndWith("GRANT EXECUTE ON FUNCTION public.app_inbound_documentos_para_indice(uuid) TO cae_app_runtime;");
        Regex.Matches(Sql, "GRANT ").Should().ContainSingle();
    }
}
