using System.Text.Json;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Infrastructure.Inbound;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace CaeManager.IntegrationTests.Inbound.CredencialesAcceso;

/// <summary>
/// H-6 del plan Inbound: el llavero de la credencial de acceso toma la hora del <see cref="TimeProvider"/> inyectado y no del
/// reloj del sistema. La fecha de creación de cada clave (la primera, la de una rotación programada y la de una de
/// emergencia) es la del reloj. La espera del cerrojo de fichero usa la marca monótona del mismo reloj; este test no la
/// ejercita (no hay contención).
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
    public void La_fecha_de_creacion_de_cada_clave_sale_del_reloj_inyectado()
    {
        var firmante = Crear();
        firmante.Firmar(Credencial());
        CreadaUtcDeLaActiva().Should().Be(new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc));

        _reloj.Ahora = new DateTimeOffset(2027, 3, 5, 9, 30, 0, TimeSpan.Zero);
        firmante.Rotar();
        CreadaUtcDeLaActiva().Should().Be(new DateTime(2027, 3, 5, 9, 30, 0, DateTimeKind.Utc));

        _reloj.Ahora = new DateTimeOffset(2027, 4, 1, 12, 0, 0, TimeSpan.Zero);
        firmante.RotarDeEmergencia();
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
