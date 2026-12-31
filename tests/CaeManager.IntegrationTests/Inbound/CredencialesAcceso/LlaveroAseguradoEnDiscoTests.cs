using System.Text.Json;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace CaeManager.IntegrationTests.Inbound.CredencialesAcceso;

/// <summary>
/// Tras publicar el llavero se vuelca a disco el nombre del fichero, y lo que no se ha podido asegurar no se da por bueno: ni al
/// escribirlo, ni cuando otro lo encuentra ya escrito. No prueba una caída real, que exige cortar la máquina.
/// </summary>
public sealed class LlaveroAseguradoEnDiscoTests : IDisposable
{
    private const string Kid = "00112233aabbccdd";
    private static readonly DateOnly Hoy = new(2026, 12, 27);

    private readonly string _directorio = Path.Combine(Path.GetTempPath(), "llavero-disco-" + Guid.NewGuid().ToString("N"));
    private readonly EphemeralDataProtectionProvider _proteccion = new();
    private readonly List<(string Carpeta, string? Activa)> _volcados = [];
    private Func<bool> _resultado = () => true;

    public void Dispose()
    {
        if (Directory.Exists(_directorio))
            Directory.Delete(_directorio, recursive: true);
    }

    private string Fichero => Path.Combine(_directorio, "llavero.json");

    private LlaveroCredencialAcceso Crear(ILogger? registrador = null) => new(Fichero, _proteccion, registrador)
    {
        VolcarCarpeta = carpeta =>
        {
            _volcados.Add((carpeta, ActivaEnDisco()));
            return _resultado();
        }
    };

    private string? ActivaEnDisco()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Fichero));
        return json.RootElement.GetProperty("Claves").EnumerateArray().Single(c => c.GetProperty("Activa").GetBoolean()).GetProperty("Kid").GetString();
    }

    private static void Firmar(LlaveroCredencialAcceso llavero, DateOnly hasta) => llavero.ActivaParaFirmar(hasta).Privada.Dispose();

    private static void Rotar(LlaveroCredencialAcceso llavero, bool emergencia)
    {
        if (emergencia)
            llavero.RotarDeEmergencia(Kid, llavero.ConsultarActiva().Activa);
        else
            llavero.Rotar(Hoy, Kid);
    }

    [Fact]
    public void Sin_cambiarlo_se_vuelca_con_la_llamada_del_sistema()
    {
        var llavero = new LlaveroCredencialAcceso(Fichero, _proteccion);

        llavero.VolcarCarpeta.Should().Be((Func<string, bool>)SincronizacionDeCarpeta.Volcar);
        Rotar(llavero, emergencia: false);
        ActivaEnDisco().Should().Be(Kid);
    }

    [Fact]
    public void Cada_version_se_vuelca_una_vez_despues_de_publicarla()
    {
        var llavero = Crear();

        Firmar(llavero, Hoy);
        Firmar(llavero, Hoy);
        _volcados.Should().ContainSingle("la segunda firma no cambia el fichero").Which.Should().Be((_directorio, ActivaEnDisco()));

        Firmar(llavero, Hoy.AddDays(1));
        _volcados.Should().HaveCount(2, "la fecha máxima firmada también se guarda");

        Rotar(llavero, emergencia: false);
        _volcados.Should().HaveCount(3).And.Subject.Last().Should().Be((_directorio, Kid));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Si_no_se_puede_volcar_la_rotacion_falla_y_repetirla_lo_asegura_sin_rotar_otra_vez(bool emergencia)
    {
        var llavero = Crear();
        Firmar(llavero, Hoy);
        _resultado = () => throw new IOException("no se pudo volcar");

        FluentActions.Invoking(() => Rotar(llavero, emergencia)).Should().Throw<LlaveroSinAsegurarException>()
            .Which.Message.Should().NotContain(_directorio);
        ActivaEnDisco().Should().Be(Kid, "ya está publicada y los demás procesos la usan");
        llavero.Vigentes(Hoy).Should().ContainSingle(c => c.Activa).Which.Kid.Should().Be(Kid);
        FluentActions.Invoking(() => Rotar(llavero, emergencia)).Should().Throw<LlaveroSinAsegurarException>("sigue sin asegurarse");

        _resultado = () => true;
        var contenido = File.ReadAllText(Fichero);
        Rotar(llavero, emergencia);

        File.ReadAllText(Fichero).Should().Be(contenido, "la clave ya era la activa");
        _volcados.Should().HaveCount(4);
        Directory.GetFiles(_directorio, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void Quien_firma_asegura_antes_lo_que_otro_proceso_no_llego_a_asegurar()
    {
        _resultado = () => throw new IOException("no se pudo volcar");
        FluentActions.Invoking(() => Firmar(Crear(), Hoy)).Should().Throw<LlaveroSinAsegurarException>();
        var otroProceso = Crear();
        otroProceso.Vigentes(Hoy).Should().ContainSingle("leer no asegura nada, tampoco falla");

        FluentActions.Invoking(() => Firmar(otroProceso, Hoy)).Should().Throw<LlaveroSinAsegurarException>();
        _resultado = () => true;
        Firmar(otroProceso, Hoy);
        Firmar(otroProceso, Hoy);

        _volcados.Should().HaveCount(3);
    }

    [Fact]
    public void Haber_asegurado_una_version_no_da_por_asegurada_la_que_otro_publica_despues()
    {
        var uno = Crear();
        Firmar(uno, Hoy);
        _resultado = () => throw new IOException("no se pudo volcar");
        var otro = Crear();
        FluentActions.Invoking(() => Rotar(otro, emergencia: false)).Should().Throw<LlaveroSinAsegurarException>();
        // Firma la misma fecha que después pide el primero: así su firma no cambia el fichero y no lo asegura al guardar.
        FluentActions.Invoking(() => Firmar(otro, Hoy)).Should().Throw<LlaveroSinAsegurarException>();
        // Leerla antes, sin el cerrojo de fichero, tampoco la da por asegurada.
        uno.Vigentes(Hoy).Should().Contain(c => c.Activa && c.Kid == Kid);

        FluentActions.Invoking(() => Firmar(uno, Hoy)).Should().Throw<LlaveroSinAsegurarException>();
        _resultado = () => true;
        Firmar(uno, Hoy);

        _volcados.Should().HaveCount(5);
    }

    [Fact]
    public void Donde_no_se_pueden_volcar_carpetas_se_guarda_igual_y_en_Linux_se_avisa_una_vez()
    {
        _resultado = () => false;
        var avisos = new Avisos();
        var llavero = Crear(avisos);

        Rotar(llavero, emergencia: false);
        Firmar(llavero, Hoy);

        ActivaEnDisco().Should().Be(Kid);
        avisos.Textos.Where(t => t.Contains("no permite volcar carpetas")).Should().HaveCount(OperatingSystem.IsLinux() ? 1 : 0)
            .And.OnlyContain(t => !t.Contains(_directorio));
    }

    private sealed class Avisos : ILogger
    {
        public List<string> Textos { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Textos.Add(formatter(state, exception));
    }
}
