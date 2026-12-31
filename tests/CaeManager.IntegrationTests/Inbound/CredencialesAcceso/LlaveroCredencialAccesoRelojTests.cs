using System.Text.Json;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Inbound;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.IntegrationTests.Inbound.CredencialesAcceso;

/// <summary>
/// H-6 del plan Inbound: el llavero de la credencial de acceso toma la hora del <see cref="TimeProvider"/> inyectado y no del
/// reloj del sistema. La fecha de creación de cada clave (la primera, la de una rotación programada y la de una de
/// emergencia) es la del reloj. La espera del cerrojo de fichero usa la marca monótona del mismo reloj.
/// </summary>
public sealed class LlaveroCredencialAccesoRelojTests : IDisposable
{
    private readonly string _directorio = Path.Combine(Path.GetTempPath(), "llavero-reloj-" + Guid.NewGuid().ToString("N"));
    private readonly RelojFijo _reloj = new(new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_directorio))
            Directory.Delete(_directorio, recursive: true);
    }

    private string Fichero => Path.Combine(_directorio, "llavero.json");

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private FirmanteCredencialAcceso Crear() =>
        new(new LlaveroCredencialAcceso(Fichero, new EphemeralDataProtectionProvider(), reloj: _reloj),
            Options.Create(new OpcionesFirmaCredencialAcceso()), _reloj);

    private static CredencialParaFirmar Credencial() =>
        new(Guid.Parse("1111111a-2222-3333-4444-55555555555b"), 3,
            [new CentroConFechaMaxima(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), new DateOnly(2026, 12, 31))]);

    [Fact]
    public void Sin_ruta_configurada_la_rotacion_usa_el_directorio_de_claves_bajo_la_raiz_de_la_aplicacion()
    {
        var entorno = new EntornoDePrueba("Testing") { ContentRootPath = _directorio };
        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().Build(), entorno);
        servicios.AddLogging();
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        using var proveedor = servicios.BuildServiceProvider(validateScopes: true);
        var firmante = proveedor.GetRequiredService<FirmanteCredencialAcceso>();
        var kid = firmante.NuevoKid();
        firmante.Rotar(kid);
        var ruta = Path.Combine(_directorio, "App_Data", "dataprotection-keys", "llavero-credencial-acceso.json");
        using var json = JsonDocument.Parse(File.ReadAllText(ruta));
        json.RootElement.GetProperty("Claves").EnumerateArray().Single(c => c.GetProperty("Activa").GetBoolean())
            .GetProperty("Kid").GetString().Should().Be(kid);
    }

    [Fact]
    public void El_candado_ocupado_agota_diez_segundos_monotonos_sin_sustituir_el_fichero()
    {
        var reloj = new RelojDelCandado();
        var firmante = new FirmanteCredencialAcceso(
            new LlaveroCredencialAcceso(Fichero, new EphemeralDataProtectionProvider(), reloj: reloj),
            Options.Create(new OpcionesFirmaCredencialAcceso()), reloj);
        firmante.Rotar();
        var anterior = File.ReadAllBytes(Fichero);
        using var candado = new FileStream(Fichero + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        reloj.Medir = true;
        Action rotar = () => firmante.Rotar();
        rotar.Should().Throw<IOException>();
        reloj.Lecturas.Should().Be(3, "a los nueve segundos reintenta y al llegar a diez deja de esperar");
        File.ReadAllBytes(Fichero).Should().Equal(anterior);
    }

    private sealed class RelojDelCandado : TimeProvider
    {
        public bool Medir { get; set; }
        public int Lecturas { get; private set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => !Medir ? 0 : (++Lecturas) switch
        {
            1 => 0,
            2 => 9,
            3 => 10,
            _ => throw new InvalidOperationException("La rotación siguió esperando después de diez segundos."),
        };
    }

    [Fact]
    public void La_fecha_de_creacion_de_cada_clave_sale_del_reloj_inyectado()
    {
        var firmante = Crear();
        firmante.Firmar(Credencial());
        CreadaUtcDeLaActiva().Should().Be(new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc));

        _reloj.Ahora = new DateTimeOffset(2027, 3, 5, 9, 30, 0, TimeSpan.Zero);
        firmante.Rotar();
        CreadaUtcDeLaActiva().Should().Be(new DateTime(2027, 3, 5, 9, 30, 0, DateTimeKind.Utc));

        _reloj.Ahora = new DateTimeOffset(2027, 4, 1, 12, 0, 0, TimeSpan.Zero);
        firmante.RotarDeEmergencia(firmante.NuevoKid(), new(firmante.ClavesPublicasVigentes().Single(c => c.Activa).Kid));
        CreadaUtcDeLaActiva().Should().Be(new DateTime(2027, 4, 1, 12, 0, 0, DateTimeKind.Utc));
    }

    private DateTime CreadaUtcDeLaActiva()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Fichero));
        return json.RootElement.GetProperty("Claves").EnumerateArray()
            .Single(c => c.GetProperty("Activa").GetBoolean())
            .GetProperty("CreadaUtc").GetDateTime().ToUniversalTime();
    }
}
