using System.Diagnostics;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.E2ETests.Rendimiento;
using CaeManager.Web.Services;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Serilog.Events;
using Serilog.Parsing;

namespace CaeManager.Web.Tests.Rendimiento;

public sealed class MedidorConsultasSqlTests : IDisposable
{
    private readonly string _directorio = Path.Combine(Path.GetTempPath(), $"medidor-sql-{Guid.NewGuid():N}");

    public MedidorConsultasSqlTests() => Directory.CreateDirectory(_directorio);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Lee_desde_la_marca_y_todas_las_rotaciones_sin_contar_el_historial(int rotaciones)
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var anterior = Path.Combine(_directorio, "log-20261024.txt");
        File.WriteAllText(anterior, Entrada("SELECT historial"), new UTF8Encoding(false));
        var marca = medidor.MarcarAhora();
        File.AppendAllText(anterior, Entrada("SELECT anterior"));
        for (var i = 0; i < rotaciones; i++)
            File.WriteAllText(Path.Combine(_directorio, $"log-202610{25 + i}.txt"), Entrada($"SELECT nuevo{i}"));

        // El orden debe depender del nombre diario, incluso si se toca después el anterior.
        File.SetLastWriteTimeUtc(anterior, DateTime.UtcNow.AddMinutes(1));
        var comandos = medidor.ComandosDesde(marca);

        Assert.Equal(1 + rotaciones, comandos.Count);
        Assert.Equal("SELECT anterior", comandos[0].Sql);
        for (var i = 0; i < rotaciones; i++)
            Assert.Equal($"SELECT nuevo{i}", comandos[i + 1].Sql);
    }

    [Fact]
    public void Rechaza_la_perdida_del_fichero_marcado_aunque_exista_el_nuevo()
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var anterior = Path.Combine(_directorio, "log-20261024.txt");
        File.WriteAllText(anterior, Entrada("SELECT anterior"));
        var marca = medidor.MarcarAhora();
        File.Delete(anterior);
        File.WriteAllText(Path.Combine(_directorio, "log-20261025.txt"), Entrada("SELECT nuevo"));

        Assert.Throws<InvalidOperationException>(() => medidor.ComandosDesde(marca));
    }

    [Fact]
    public void Rechaza_el_truncado_del_fichero_marcado()
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var fichero = Path.Combine(_directorio, "log-20261024.txt");
        File.WriteAllText(fichero, Entrada("SELECT anterior"));
        var marca = medidor.MarcarAhora();
        File.WriteAllText(fichero, string.Empty);

        Assert.Throws<InvalidOperationException>(() => medidor.ComandosDesde(marca));
    }

    [Fact]
    public void Lee_el_primer_fichero_si_no_existia_log_al_marcar()
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var marca = medidor.MarcarAhora();
        File.WriteAllText(Path.Combine(_directorio, "log-20261025.txt"), Entrada("SELECT nuevo"));

        Assert.Equal("SELECT nuevo", Assert.Single(medidor.ComandosDesde(marca)).Sql);
    }

    [Fact]
    public void Ignora_los_ficheros_de_otra_fixture_y_no_cuenta_los_set_config()
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-Mia-*.txt");
        var marca = medidor.MarcarAhora();
        File.WriteAllText(Path.Combine(_directorio, "log-Mia-20261025.txt"),
            Entrada("SELECT 1 FROM \"Empresas\"") + Entrada("SELECT set_config('app.tenant', 'x', false)"));
        File.WriteAllText(Path.Combine(_directorio, "log-Otra-20261026.txt"), Entrada("SELECT 1 FROM \"Empresas\""));

        var comandos = medidor.ComandosDesde(marca);

        Assert.Equal(2, comandos.Count);
        Assert.Equal(1, MedidorConsultasSql.Contar(comandos, "FROM \"Empresas\""));
    }

    /// <summary>
    /// R-14: el presupuesto cuenta todos los comandos de navegación (también los
    /// <c>set_config</c> del Tenant, cada uno una ida y vuelta) y se excede con uno de más; el límite exacto cabe. Este
    /// test es la mitad local del guardián de <c>ConsultasPorNavegacionTests</c> (E2E, solo CI): comprueba que el
    /// comparador se pone en rojo exactamente al pasar el techo, con un log sintético.
    /// </summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(4, true)]
    [InlineData(6, false)]
    public void El_presupuesto_de_comandos_totales_cuenta_los_set_config_y_se_excede_con_uno_de_mas(int techo, bool excede)
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var marca = medidor.MarcarAhora();
        File.WriteAllText(Path.Combine(_directorio, "log-20261025.txt"),
            Entrada("SELECT set_config('app.tenant', 'x', false)") + Entrada("SELECT 1 FROM \"Empresas\"") +
            Entrada("SELECT 1 FROM \"Empresas\"") + Entrada("SELECT set_config('app.tenant', 'y', false)") +
            Entrada("SELECT 1 FROM \"Incidencias\""));

        var comandos = medidor.ComandosDesde(marca);

        Assert.Equal(5, MedidorConsultasSql.ContarTotal(comandos));
        Assert.Equal(3, MedidorConsultasSql.Contar(comandos, "SELECT 1"));
        Assert.Equal(excede, MedidorConsultasSql.Excede(comandos, techo));
    }

    [Theory]
    [InlineData(81, true)]
    [InlineData(80, false)]
    public async Task Solo_el_trabajo_de_Sistema_queda_fuera_del_presupuesto(int navegacion, bool excede)
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var marca = medidor.MarcarAhora();
        var observador = new ObservadorComandosSql(Path.Combine(_directorio, "log-20261025.txt"));
        using var fuente = new DiagnosticListener("Microsoft.EntityFrameworkCore");
        observador.OnNext(fuente);
        // El mismo SQL en ambos contextos. La navegación ordinaria no declara actor.
        using var comando = new NpgsqlCommand("SELECT 1");
        void Ejecutar() => fuente.Write(RelationalEventId.CommandExecuted.Name!, new { Command = comando });

        Ejecutar();
        using (AmbitoActorAuditoria.EstablecerSistema())
        {
            await Task.Yield();
            Ejecutar();
            Ejecutar();
        }
        for (var i = 1; i < navegacion; i++)
            Ejecutar();

        var comandos = medidor.ComandosDesde(marca);
        Assert.Equal(navegacion + 2, comandos.Count);
        Assert.Equal(navegacion, MedidorConsultasSql.ContarTotal(comandos));
        Assert.Equal(navegacion, MedidorConsultasSql.Contar(comandos, "SELECT 1"));
        Assert.Equal($"{navegacion}x SELECT 1", MedidorConsultasSql.Desglose(comandos));
        Assert.Equal(excede, MedidorConsultasSql.Excede(comandos, 80));
    }

    [Fact]
    public void Un_comando_sin_contexto_cuenta_aunque_el_SQL_contenga_la_marca_de_fondo()
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var marca = medidor.MarcarAhora();
        File.WriteAllText(Path.Combine(_directorio, "log-20261025.txt"),
            Entrada("SELECT '[Actor=Sistema] Executed DbCommand'"));

        var comandos = medidor.ComandosDesde(marca);
        Assert.False(Assert.Single(comandos).EsDeFondo);
        Assert.Equal(1, MedidorConsultasSql.ContarTotal(comandos));
    }

    [Fact]
    public void El_desglose_agrupa_por_forma_de_comando_del_mas_repetido_al_menos()
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var marca = medidor.MarcarAhora();
        File.WriteAllText(Path.Combine(_directorio, "log-20261025.txt"),
            Entrada("SELECT 1 FROM \"A\"") + Entrada("SELECT set_config('app.tenant', 'x', false)") +
            Entrada("SELECT set_config('app.tenant', 'y', false)") + Entrada("SELECT set_config('app.tenant', 'z', false)") +
            Entrada("SELECT 1 FROM \"A\""));

        Assert.Equal(
            "3x set_config(tenant) | 2x SELECT 1 FROM \"A\"",
            MedidorConsultasSql.Desglose(medidor.ComandosDesde(marca)));
    }

    [Fact]
    public void El_desglose_no_funde_dos_SELECT_con_las_mismas_columnas_y_distinta_tabla()
    {
        var columnas = "SELECT e.\"Id\", e.\"RazonSocial\", e.\"Cif\", e.\"CreadoEnUtc\", e.\"NivelServicio\", e.\"Otra\"";
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var marca = medidor.MarcarAhora();
        File.WriteAllText(Path.Combine(_directorio, "log-20261025.txt"),
            Entrada($"{columnas} FROM \"Empresas\" AS e") + Entrada($"{columnas} FROM \"Subcontratas\" AS e") +
            Entrada($"{columnas} FROM \"Subcontratas\" AS e"));

        var desglose = MedidorConsultasSql.Desglose(medidor.ComandosDesde(marca));

        Assert.StartsWith("2x ", desglose);
        Assert.Contains("FROM \"Subcontratas\"", desglose);
        Assert.Contains(" | 1x ", desglose);
        Assert.Contains("FROM \"Empresas\"", desglose);
    }

    [Fact]
    public void La_retencion_de_ficheros_anteriores_a_la_marca_no_invalida_el_recuento()
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var antiguo = Path.Combine(_directorio, "log-20261001.txt");
        var marcado = Path.Combine(_directorio, "log-20261024.txt");
        File.WriteAllText(antiguo, Entrada("SELECT antiguo"));
        File.WriteAllText(marcado, Entrada("SELECT historial"));
        var marca = medidor.MarcarAhora();
        File.AppendAllText(marcado, Entrada("SELECT nuevo"));
        File.Delete(antiguo);

        Assert.Equal("SELECT nuevo", Assert.Single(medidor.ComandosDesde(marca)).Sql);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Un_SQL_de_varias_lineas_se_lee_compactado(string salto)
    {
        var medidor = new MedidorConsultasSql(_directorio, "log-*.txt");
        var marca = medidor.MarcarAhora();
        File.WriteAllText(Path.Combine(_directorio, "log-20261025.txt"),
            Entrada($"SELECT count(*)::int{salto}FROM \"Empresas\" AS e{salto}WHERE e.\"Activa\"", salto));

        Assert.Equal("SELECT count(*)::int FROM \"Empresas\" AS e WHERE e.\"Activa\"", Assert.Single(medidor.ComandosDesde(marca)).Sql);
    }

    /// <summary>La entrada que EF deja en el fichero, escrita con el formato de la aplicación.</summary>
    private static string Entrada(string sql, string salto = "\n")
    {
        using var texto = new StringWriter();
        new FormatoDeTextoDelRegistro(FormatoDeTextoDelRegistro.LineaDeFichero).Format(
            new LogEvent(
                new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.FromHours(2)), LogEventLevel.Information, null,
                new MessageTemplateParser().Parse($"Executed DbCommand ({{elapsed}}ms){salto}{{commandText:l}}"),
                [new("elapsed", new ScalarValue(1)), new("commandText", new ScalarValue(sql))]),
            texto);
        return texto.ToString();
    }

    public void Dispose() => Directory.Delete(_directorio, recursive: true);
}
