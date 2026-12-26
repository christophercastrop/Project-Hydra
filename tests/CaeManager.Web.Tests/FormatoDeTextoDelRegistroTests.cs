using CaeManager.Web.Services;
using FluentAssertions;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CaeManager.Web.Tests;

/// <summary>La consola es de todo el proceso: estas pruebas la sustituyen y no pueden coincidir con otras.</summary>
[CollectionDefinition(nameof(ConsolaDelProceso), DisableParallelization = true)]
public class ConsolaDelProceso;

/// <summary>Lo que se lee en la consola y en el fichero del registro, escrito por las dos salidas de verdad.</summary>
[Collection(nameof(ConsolaDelProceso))]
public sealed class FormatoDeTextoDelRegistroTests : IDisposable
{
    private readonly DirectoryInfo _carpeta = Directory.CreateTempSubdirectory("formato-registro-");

    public void Dispose() => _carpeta.Delete(recursive: true);

    [Fact]
    public void Un_evento_corriente_sale_como_en_el_fichero_por_defecto_de_Serilog()
    {
        var (fichero, consola, porDefecto) = Escribir(registro => registro.Warning(
            "Aviso {Id} de {Nombre} con {@Datos} y ruta C:\\nueva", 7, "Informática Ñandú", new { Uno = 1, Dos = "b" }));

        fichero.Should().Be(porDefecto);
        consola.Should().MatchRegex(@"^\[\d\d:\d\d:\d\d WRN\] Aviso 7 de Informática Ñandú con ")
            .And.EndWith(porDefecto[porDefecto.IndexOf("Aviso", StringComparison.Ordinal)..]);
    }

    [Theory]
    [InlineData("\n", @"\n")]
    [InlineData("\r\n", @"\r\n")]
    [InlineData("\t", @"\t")]
    [InlineData("\0", @"\u0000")]
    [InlineData("\u001B[31m", @"\u001B[31m")]
    [InlineData("\u007F", @"\u007F")]
    [InlineData("\u0085", @"\u0085")]
    [InlineData("\u2028", @"\u2028")]
    [InlineData("\u2029", @"\u2029")]
    [InlineData("\u202E", @"\u202E")]
    [InlineData("\u200B", @"\u200B")]
    public void Un_caracter_que_no_se_ve_sale_con_su_codigo_en_la_misma_linea(string caracter, string escrito)
    {
        var (fichero, consola, _) = Escribir(registro => registro.Information("Valor {Valor}.", $"uno{caracter}dos"));

        foreach (var texto in new[] { fichero, consola })
        {
            texto.Should().EndWith($"INF] Valor uno{escrito}dos.{Environment.NewLine}");
            LineasDe(texto).Should().ContainSingle();
        }
    }

    [Fact]
    public void La_traza_de_una_excepcion_va_entera_y_con_sangria_debajo_de_su_linea()
    {
        var excepcion = Lanzada("fallo\nen dos líneas\u001B\r\u0085\u2028fin", new InvalidOperationException("causa"));

        var (fichero, consola, _) = Escribir(registro => registro.Error(excepcion, "No se pudo leer"));

        foreach (var texto in new[] { fichero, consola })
        {
            var lineas = LineasDe(texto);
            lineas[0].Should().EndWith("ERR] No se pudo leer");
            lineas.Skip(1).Should().OnlyContain(l => l.StartsWith("    ", StringComparison.Ordinal));
            lineas.Should().Contain("    en dos líneas" + @"\u001B\r\u0085\u2028fin");
            // Quitada la sangría, es la traza de .NET, con su tipo, su causa y sus llamadas.
            string.Join('\n', lineas.Skip(1).Select(l => l[4..]))
                .Should().Be(excepcion.ToString().Replace("\r\n", "\n").Replace("\u001B\r\u0085\u2028", @"\u001B\r\u0085\u2028"))
                .And.Contain("System.InvalidOperationException: causa").And.Contain($"   at {typeof(FormatoDeTextoDelRegistroTests)}.");
        }
    }

    [Theory]
    [InlineData(true, " (ToString: System.NotSupportedException)")]
    [InlineData(false, "")]
    public void Una_excepcion_cuya_traza_no_se_puede_leer_deja_su_tipo_en_las_dos_salidas(bool falla, string motivo)
    {
        var (fichero, consola, _) = Escribir(registro => registro.Error(new SinTraza(falla), "No se pudo leer"));

        foreach (var texto in new[] { fichero, consola })
            LineasDe(texto).Should().HaveCount(2).And.HaveElementAt(1, $"    {typeof(SinTraza)}{motivo}");
    }

    [Fact]
    public void Los_datos_de_un_objeto_o_de_un_diccionario_tampoco_parten_la_linea()
    {
        var (fichero, consola, _) = Escribir(registro => registro.Information(
            "{@Objeto} {Diccionario}", new { Uno = "a\n\u2028b" }, new Dictionary<string, string> { ["c\n\u0085d"] = "e\u202Ef" }));

        foreach (var texto in new[] { fichero, consola })
        {
            LineasDe(texto).Should().ContainSingle();
            texto.TrimEnd().Should().NotContainAny("\n", "\u2028", "\u0085", "\u202E")
                .And.Contain(@"\u2028b").And.Contain(@"\u0085d").And.Contain(@"\u202Ef");
        }
    }

    private sealed class SinTraza(bool falla) : Exception
    {
        public override string ToString() => falla ? throw new NotSupportedException() : null!;
    }

    private static Exception Lanzada(string mensaje, Exception causa)
    {
        try
        {
            throw new FormatException(mensaje, causa);
        }
        catch (FormatException excepcion)
        {
            return excepcion;
        }
    }

    private static string[] LineasDe(string texto) =>
        texto[..^Environment.NewLine.Length].Split(Environment.NewLine);

    /// <summary>El mismo evento por las dos salidas de la aplicación y por un fichero con el formato por defecto.</summary>
    private (string Fichero, string Consola, string PorDefecto) Escribir(Action<Logger> evento)
    {
        var salida = Console.Out;
        using var consola = new StringWriter();
        Console.SetOut(consola);
        try
        {
            var configuracion = new LoggerConfiguration();
            FormatoDeTextoDelRegistro.Escribir(configuracion.WriteTo, Path.Combine(_carpeta.FullName, "log-.txt"));
            configuracion.WriteTo.File(Path.Combine(_carpeta.FullName, "por-defecto.txt"));
            using var registro = configuracion.CreateLogger();
            evento(registro);
        }
        finally
        {
            Console.SetOut(salida);
        }

        var fichero = _carpeta.GetFiles("log-*.txt").Should().ContainSingle().Subject;
        fichero.Name.Should().MatchRegex(@"^log-\d{8}\.txt$", "hay un fichero por día");
        return (File.ReadAllText(fichero.FullName), consola.ToString(),
            File.ReadAllText(Path.Combine(_carpeta.FullName, "por-defecto.txt")));
    }
}
