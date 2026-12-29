using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorContratosVinculadosTec" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tec_contratos_vinculados()</c> (migración
/// <c>AnadeAsignacionYCorteLecturaInbound</c>) y no por EF: los contratos de acceso viven en los Tenants TCE y la RLS
/// <c>aislamiento_tenant</c> los oculta, como debe, a la conexión del Tenant TEC. No pasa ningún parámetro: el Tenant TEC
/// lo toma la función del contexto firmado. Mismo patrón que <see cref="LectorCredencialesTecEnBase"/>.
/// </remarks>
public class LectorContratosVinculadosTecEnBase(CaeManagerDbContext dbContext) : ILectorContratosVinculadosTec
{
    public async Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database.SqlQuery<FilaContratoVinculado>($"SELECT v.*, v.\"ContratoAccesoId\" IN (SELECT s.\"ContratoAccesoId\" FROM app_inbound_tec_estado_centros() s WHERE s.\"CentroEliminado\") AS \"CentroEliminado\" FROM app_inbound_tec_contratos_vinculados() v").ToListAsync(cancellationToken);

        return filas
            .Select(f => new ContratoVinculadoTecDto(
                f.ContratoAccesoId, f.TenantTceId, f.NombreTce, f.CentroId, f.CentroNombre, f.Estado, f.FechaInicio, f.FechaFin,
                f.FechaCierreReal)
            {
                CentroEliminado = f.CentroEliminado
            })
            .ToList();
    }

    /// <remarks>Por <c>app_inbound_tec_participacion_vigente()</c> (migración <c>AnadeParticipacionVigenteContratosTec</c>), sin parámetros.</remarks>
    public async Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database.SqlQuery<FilaParticipacionVigente>($"SELECT * FROM app_inbound_tec_participacion_vigente()").ToListAsync(cancellationToken);

        return filas.Where(f => f.ParticipacionVigente).Select(f => f.ContratoAccesoId).ToHashSet();
    }

    /// <remarks>Por <c>app_inbound_tec_participacion_asignable(p_contrato)</c> (migración
    /// <c>AnadeParticipacionAsignableContratosTec</c>): el id solo filtra; el Tenant TEC sale del contexto firmado.</remarks>
    public async Task<bool> ContratoAdmiteAsignacionesAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database.SqlQuery<Guid>($"SELECT \"ContratoAccesoId\" AS \"Value\" FROM app_inbound_tec_participacion_asignable({contratoAccesoId})").ToListAsync(cancellationToken);

        return filas.Contains(contratoAccesoId);
    }

    /// <remarks>Por <c>app_inbound_tec_limites_superados(p_contrato, p_trabajadores)</c> (migración
    /// <c>AnadeContratoGeneralYLimites</c>): los identificadores solo filtran; el Tenant TEC sale del contexto firmado.</remarks>
    public async Task<IReadOnlyList<LimiteTrabajadoresSuperado>> LimitesSuperadosAsync(
        Guid contratoAccesoId, IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken = default)
    {
        var trabajadores = trabajadorIds.ToArray();
        return await dbContext.Database.SqlQuery<LimiteTrabajadoresSuperado>($"SELECT * FROM app_inbound_tec_limites_superados({contratoAccesoId}, {trabajadores})").ToListAsync(cancellationToken);
    }

    /// <remarks>
    /// La primera llamada toma el candado del contrato aunque no admita asignaciones. Si no las admite,
    /// una única lectura decide si ocupa plazas y si su Centro está de baja.
    /// </remarks>
    public async Task<PlazasDelContratoTec> PlazasDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        if (await ContratoAdmiteAsignacionesAsync(contratoAccesoId, cancellationToken))
            return PlazasDelContratoTec.Cuentan;

        var bajas = await dbContext.Database.SqlQuery<bool>($"SELECT s.\"CentroEliminado\" AS \"Value\" FROM app_inbound_tec_estado_centros() s WHERE s.\"ContratoAccesoId\" = {contratoAccesoId} AND s.\"OcupaPlazas\"").ToListAsync(cancellationToken);
        if (bajas.Count == 0)
            return PlazasDelContratoTec.NoCuentan;

        return bajas.Single() ? PlazasDelContratoTec.CuentanConCentroDeBaja : PlazasDelContratoTec.Cuentan;
    }

    private sealed class FilaParticipacionVigente
    {
        public Guid ContratoAccesoId { get; init; }
        public bool ParticipacionVigente { get; init; }
    }

    // La forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaContratoVinculado
    {
        public Guid ContratoAccesoId { get; init; }
        public Guid TenantTceId { get; init; }
        public string? NombreTce { get; init; }
        public Guid CentroId { get; init; }
        public string? CentroNombre { get; init; }
        public string Estado { get; init; } = string.Empty;
        public DateOnly FechaInicio { get; init; }
        public DateOnly? FechaFin { get; init; }
        public DateOnly? FechaCierreReal { get; init; }
        public bool CentroEliminado { get; init; }
    }
}
