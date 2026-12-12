using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// B-22, PR 2: la escritura que se concede sobre <c>VeredictosInbound</c>, sin base de datos. El comportamiento bajo
/// <c>cae_app_runtime</c> (privilegios efectivos, disparador y RLS) lo prueba <c>VeredictosInboundBajoRuntimeTests</c> en CI.
/// </summary>
public class ConcedeEscrituraVeredictosInboundEsquemaTests
{
    private const string Veredictos = "public.\"VeredictosInbound\"";

    private static readonly string[] Transicion = ["Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId"];

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();

    private static string[] ColumnasDelUpdate(string sql, string verbo) =>
        Regex.Match(sql, verbo + @" UPDATE \(([^)]*)\)").Groups[1].Value
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Trim('"'))
            .ToArray();

    [Fact]
    public void Up_concede_a_runtime_solo_INSERT_y_el_UPDATE_de_las_columnas_de_la_transicion()
    {
        // Mata: conceder UPDATE de toda la tabla o de una columna congelada, DELETE, TRUNCATE o ALL, o escritura a otro rol.
        var up = new ConcedeEscrituraVeredictosInbound().UpOperations;
        up.Should().HaveCount(2).And.AllBeOfType<SqlOperation>();
        up.Cast<SqlOperation>().Select(o => o.Sql).Should().Equal(
            ConcedeEscrituraVeredictosInbound.Concede, ConcedeEscrituraVeredictosInbound.FuncionConEvidenciaCoherente);

        var sql = Normalizar(ConcedeEscrituraVeredictosInbound.Concede);
        Regex.Matches(sql, "GRANT ").Should().HaveCount(2);
        sql.Should().Contain($"GRANT INSERT ON TABLE {Veredictos} TO cae_app_runtime;");
        sql.Should().Contain($"ON TABLE {Veredictos} TO cae_app_runtime;");
        ColumnasDelUpdate(sql, "GRANT").Should().Equal(Transicion);
        Regex.Matches(sql, @"\b(DELETE|TRUNCATE|ALL|SELECT)\b").Should().BeEmpty();
        Regex.Matches(sql, @"cae_app_(soporte|aprovisionamiento)|PUBLIC").Should().BeEmpty();
    }

    [Fact]
    public void Las_columnas_de_la_transicion_existen_en_la_tabla()
    {
        // El disparador congela todas las demás (VeredictosInboundEsquemaTests); aquí solo se fija que el GRANT no nombra
        // una columna que no existe, que haría fallar la migración en la base.
        var tabla = new AnadeVeredictosInbound().UpOperations.OfType<CreateTableOperation>().Single(t => t.Name == "VeredictosInbound");

        tabla.Columns.Select(c => c.Name).Should().Contain(Transicion);
    }

    [Fact]
    public void Down_retira_exactamente_lo_que_concede_Up()
    {
        var down = new ConcedeEscrituraVeredictosInbound().DownOperations;
        down.Should().HaveCount(2).And.AllBeOfType<SqlOperation>();
        down.Cast<SqlOperation>().Select(o => o.Sql).Should().Equal(
            ConcedeEscrituraVeredictosInbound.FuncionAnterior, ConcedeEscrituraVeredictosInbound.Retira);

        var sql = Normalizar(ConcedeEscrituraVeredictosInbound.Retira);
        Regex.Matches(sql, "REVOKE ").Should().HaveCount(2);
        sql.Should().Contain($"REVOKE INSERT ON TABLE {Veredictos} FROM cae_app_runtime;");
        ColumnasDelUpdate(sql, "REVOKE").Should().Equal(Transicion);
        sql.Should().NotContain("GRANT");
    }

    [Fact]
    public void El_Down_deja_el_disparador_exactamente_como_lo_creo_AnadeVeredictosInbound()
    {
        // Mata: un Down que no restaura la función o que la restaura con otra regla.
        var anterior = ConcedeEscrituraVeredictosInbound.FuncionAnterior;
        var original = AnadeVeredictosInbound.TablaVeredictos;

        anterior.Should().StartWith("CREATE OR REPLACE FUNCTION public.veredicto_inbound_solo_avanza() RETURNS trigger").And.EndWith("$$;\n");
        original.Should().Contain(string.Concat("CREATE", anterior.AsSpan("CREATE OR REPLACE".Length)));
    }

    [Fact]
    public void El_Up_solo_anade_la_guarda_de_la_evidencia_coherente_al_final_de_la_rama_Materializado()
    {
        // Mata: tocar cualquier otra regla del disparador al reemplazarlo, poner la guarda en otra rama o antes de las del
        // plazo y la hora (cambiaría qué error ve cada prueba), hacerlo SECURITY DEFINER o soltar el search_path.
        var up = ConcedeEscrituraVeredictosInbound.FuncionConEvidenciaCoherente;
        var guarda = ConcedeEscrituraVeredictosInbound.ComprobacionEvidenciaCoherente;

        up.Replace(guarda, string.Empty, StringComparison.Ordinal).Should().Be(ConcedeEscrituraVeredictosInbound.FuncionAnterior);
        up.IndexOf(guarda, StringComparison.Ordinal).Should()
            .BeGreaterThan(up.IndexOf("TR_VeredictosInbound_HoraMaterializar", StringComparison.Ordinal))
            .And.BeLessThan(up.IndexOf("ELSIF NEW.\"Estado\" = 'Descartado'", StringComparison.Ordinal));
        up.Should().NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
    }

    [Fact]
    public void La_guarda_compara_la_evidencia_con_cada_dato_del_veredicto_que_la_evidencia_guarda()
    {
        // Mata: quitar la comparación del autor, del sentido, de la huella, de las fechas o del momento de la evidencia. Lo
        // prueba contra la base VeredictosInboundBajoRuntimeTests en CI; aquí se fija que ninguna se cae del texto.
        var guarda = Normalizar(ConcedeEscrituraVeredictosInbound.ComprobacionEvidenciaCoherente);

        guarda.Should().Contain("e.\"Id\" = NEW.\"EvidenciaId\"")
            .And.Contain("e.\"ContratoAccesoId\" = OLD.\"ContratoAccesoId\"")
            .And.Contain("e.\"DocumentoOrigenId\" = OLD.\"DocumentoOrigenId\"")
            .And.Contain("e.\"TenantOrigenId\" = OLD.\"TenantOrigenId\"")
            .And.Contain("e.\"TipoDocumentoId\" = OLD.\"TipoDocumentoId\"")
            .And.Contain("e.\"HuellaSha256\" IS NOT DISTINCT FROM OLD.\"HuellaOriginalSha256\"")
            .And.Contain("e.\"FechaEmision\" = OLD.\"FechaEmisionVista\"")
            .And.Contain("e.\"FechaVencimiento\" IS NOT DISTINCT FROM OLD.\"FechaVencimientoVista\"")
            .And.Contain("e.\"ValidadaPorUsuarioId\" = OLD.\"RegistradoPorUsuarioId\"")
            .And.Contain("e.\"CreadoEnUtc\" > OLD.\"EfectivoDesdeUtc\"")
            .And.Contain("AND NOT e.\"EstaEliminado\"")
            .And.Contain("e.\"CausaRechazo\" = OLD.\"CausaRechazo\"")
            .And.Contain("e.\"MotivoRechazo\" = OLD.\"MotivoRechazo\"")
            .And.Contain("e.\"RechazadaPorUsuarioId\" = OLD.\"RegistradoPorUsuarioId\"")
            .And.Contain("CONSTRAINT = 'TR_VeredictosInbound_EvidenciaCoherente'");
    }
}
