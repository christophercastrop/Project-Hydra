using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Inbound implementa el puerto del Núcleo <see cref="IContratosDeAccesoDeEmpresa"/> con el criterio
/// <see cref="ContratoVinculadoSinFinalizar.QueDependenDeLasEmpresas"/>. Describe los mismos contratos que el listado: exige
/// <see cref="CapacidadInbound.LeerInbound"/>, la cartera del actor y, además, el Centro visible.
/// </summary>
public sealed class ContratosDeAccesoDeEmpresaInbound(
    IContratosAccesoQueryContext contratosContext, ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound) : IContratosDeAccesoDeEmpresa
{
    public async Task<ContratosDeAccesoDeEmpresas> ListarSinTerminarAsync(
        IReadOnlyCollection<Guid> empresaIds, CancellationToken cancellationToken = default)
    {
        // Los contratos de un Centro dado de baja ya no dan acceso: no hay nada que cortar ni que avisar.
        var centrosVigentes = contratosContext.CentrosVigentes;
        var afectados = contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => centrosVigentes.Contains(c.CentroId))
            .Where(ContratoVinculadoSinFinalizar.QueDependenDeLasEmpresas(empresaIds, DiaDeNegocio.Hoy()));
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return new([], await afectados.AnyAsync(cancellationToken));

        var consulta = await ContratoAccesoAutorizacion.VisiblesAsync(afectados, alcanceDatos, cancellationToken);
        if (await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken) is { } centrosVisibles)
            consulta = consulta.Where(c => centrosVisibles.Contains(c.CentroId));

        // Una sola foto: un contrato que entrara entre el recuento y la lista taparía a otro que la persona no ve.
        return await contratosContext.EnInstantaneaDeLecturaAsync(ct => LeerAsync(afectados, consulta, empresaIds, ct), cancellationToken);
    }

    private async Task<ContratosDeAccesoDeEmpresas> LeerAsync(
        IQueryable<ContratoAcceso> afectados, IQueryable<ContratoAcceso> consulta, IReadOnlyCollection<Guid> empresaIds,
        CancellationToken cancellationToken)
    {
        var total = await afectados.CountAsync(cancellationToken);
        var contratos = await consulta
            .Select(c => new
            {
                c.Id,
                c.CentroId,
                c.Nombre,
                c.FechaInicio,
                Participaciones = c.Participaciones
                    .Where(p => !p.EstaEliminado && p.Estado == EstadoParticipacionContrato.Activa)
                    .Select(p => new Eslabon(p.Id, p.ParticipacionPadreId, p.EmpresaContratistaId, p.TenantContratistaId != null))
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        var centroIds = contratos.Select(c => c.CentroId).Distinct().ToList();
        var nombres = await centrosContext.Centros.Where(c => centroIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Nombre }).ToDictionaryAsync(c => c.Id, c => c.Nombre, cancellationToken);

        // Sin nombre, el Centro se dio de baja entre las dos lecturas.
        var visibles = contratos.Where(c => nombres.ContainsKey(c.CentroId))
            .Select(c => new ContratoDeAccesoDeEmpresa(c.Id, c.CentroId, nombres[c.CentroId], c.Nombre, c.FechaInicio,
                !CortaElAcceso(c.Participaciones, empresaIds)))
            .OrderBy(c => c.Centro, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.FechaInicio).ThenBy(c => c.Id)
            .ToList();
        return new(visibles, total > contratos.Count);
    }

    /// <summary>
    /// Si la baja corta el acceso de gente del contrato: la de alguna de esas Empresas, cuando entró directamente o tiene su Tenant TEC,
    /// o la de otra con Tenant TEC a la que subcontrata, por muchas que haya en medio. Es la dependencia que aplica la lectura de
    /// asignaciones confirmadas.
    /// </summary>
    private static bool CortaElAcceso(IReadOnlyList<Eslabon> participaciones, IReadOnlyCollection<Guid> empresaIds)
    {
        var porId = participaciones.ToDictionary(p => p.Id);
        return participaciones.Any(p =>
        {
            if (p.PadreId is null && empresaIds.Contains(p.EmpresaId))
                return true;
            if (!p.ConTenantTec)
                return false;
            for (var actual = p; actual is not null; actual = actual.PadreId is { } padre ? porId.GetValueOrDefault(padre) : null)
                if (empresaIds.Contains(actual.EmpresaId))
                    return true;
            return false;
        });
    }

    private sealed record Eslabon(Guid Id, Guid? PadreId, Guid EmpresaId, bool ConTenantTec);
}
