using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorCredencialesTec" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tec_credenciales()</c> y no por EF: las credenciales viven en los
/// Tenants TCE y la RLS <c>aislamiento_tenant</c> las oculta, como debe, a la conexión del Tenant TEC. No pasa ningún
/// parámetro: el Tenant TEC y el usuario los toma la función del contexto firmado. Mismo patrón que
/// <see cref="LectorVeredictosTecEnBase"/>. Una fila incoherente (disponible sin serie) lanza en vez de leerse como otra.
/// </remarks>
public class LectorCredencialesTecEnBase(CaeManagerDbContext dbContext) : ILectorCredencialesTec
{
    public async Task<IReadOnlyList<CredencialTecDto>> CredencialesAsync(CancellationToken cancellationToken = default)
    {
        // La función determina la vigencia con now() y fecha los datos con clock_timestamp().
        // Una transacción iniciada antes de medianoche no debe devolver la vigencia de ayer.
        var filas = await dbContext.Database.SqlQuery<FilaCredencial>($"""SELECT * FROM public.app_inbound_tec_credenciales() f WHERE (f."FechaDatosUtc" AT TIME ZONE 'Europe/Madrid')::date = (pg_catalog.now() AT TIME ZONE 'Europe/Madrid')::date""").ToListAsync(cancellationToken);

        return filas
            .Select(f => new CredencialTecDto(
                f.CredencialId, f.TenantTceId, f.TenantTceNombre, f.TrabajadorOrigenId, f.Disponible,
                f.Disponible
                    ? f.Serie ?? throw new InvalidOperationException("app_inbound_tec_credenciales devolvió una credencial disponible sin serie.")
                    : null,
                f.CentroId, f.CentroNombre, f.Disponible ? f.VigenteHasta : null, f.FechaDatosUtc))
            .ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, ColorCarne>> ColoresAsync(CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database.SqlQuery<FilaColor>($"""SELECT * FROM public.app_inbound_tec_colores_carne()""").ToListAsync(cancellationToken);

        // Una clave que esta versión no conoce lleva el color por omisión: el color no puede impedir descargar un carné.
        return filas.ToDictionary(f => f.CredencialId,
            f => Enum.TryParse<ColorCarne>(f.Color, out var color) && Enum.IsDefined(color) ? color : ColorCarne.Azul);
    }

    private sealed class FilaColor
    {
        public Guid CredencialId { get; init; }
        public string Color { get; init; } = string.Empty;
    }

    // La forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaCredencial
    {
        public Guid CredencialId { get; init; }
        public Guid TenantTceId { get; init; }
        public string TenantTceNombre { get; init; } = string.Empty;
        public Guid TrabajadorOrigenId { get; init; }
        public bool Disponible { get; init; }
        public int? Serie { get; init; }
        public Guid CentroId { get; init; }
        public string CentroNombre { get; init; } = string.Empty;
        public DateOnly? VigenteHasta { get; init; }
        public DateTime FechaDatosUtc { get; init; }
    }
}
