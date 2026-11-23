using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorIngresosTec" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tec_ingresos(p_desde, p_hasta)</c> y no por EF: la bitácora vive en
/// los Tenants TCE y la RLS <c>aislamiento_tenant</c> la oculta, como debe, a la conexión del Tenant TEC. Solo pasa el rango,
/// como parámetros: el Tenant TEC y el usuario los toma la función del contexto firmado. Mismo patrón que
/// <see cref="LectorCredencialesTecEnBase"/>. Un medio desconocido, o una salida sin medio, lanza en vez de leerse como otro.
/// </remarks>
public class LectorIngresosTecEnBase(CaeManagerDbContext dbContext) : ILectorIngresosTec
{
    public async Task<IReadOnlyList<IngresoTecFilaDto>> IngresosAsync(DateOnly desde, DateOnly hasta, CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database.SqlQuery<FilaIngreso>($"SELECT * FROM app_inbound_tec_ingresos({desde}, {hasta})").ToListAsync(cancellationToken);

        return filas
            .Select(f => new IngresoTecFilaDto(
                f.TenantTceId, f.TenantTceNombre, f.CentroId, f.CentroNombre, f.TrabajadorOrigenId, f.EntradaUtc,
                Medio(f.MedioEntrada),
                f.SalidaUtc,
                f.SalidaUtc is null
                    ? null
                    : Medio(f.MedioSalida ?? throw new InvalidOperationException("app_inbound_tec_ingresos devolvió una salida sin medio."))))
            .ToList();
    }

    private static MedioRegistroAcceso Medio(string valor) =>
        Enum.TryParse<MedioRegistroAcceso>(valor, ignoreCase: false, out var medio) && Enum.IsDefined(medio) && !int.TryParse(valor, out _)
            ? medio
            : throw new InvalidOperationException($"app_inbound_tec_ingresos devolvió un medio desconocido: {valor}.");

    // La forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaIngreso
    {
        public Guid TenantTceId { get; init; }
        public string TenantTceNombre { get; init; } = string.Empty;
        public Guid CentroId { get; init; }
        public string CentroNombre { get; init; } = string.Empty;
        public Guid TrabajadorOrigenId { get; init; }
        public DateTime EntradaUtc { get; init; }
        public string MedioEntrada { get; init; } = string.Empty;
        public DateTime? SalidaUtc { get; init; }
        public string? MedioSalida { get; init; }
    }
}
