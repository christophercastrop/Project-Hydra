using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

/// <summary>Sin matriz usa la guardada. Con una lista, incluso vacía, simula sin escribir ni modificar accesos.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerConcurrenciaCentroQuery(Guid CentroId, IReadOnlyList<ParActividades>? Matriz = null)
    : IRequest<ConcurrenciaCentroDto?>;

public sealed record PresenciaContratoDto(Guid ContratoAccesoId, Guid EmpresaContratistaId, int Presentes,
    DateTime PrimeraEntradaAbiertaUtc, bool ContratoActivo, IReadOnlyList<Guid> ActividadesDelContrato);

/// <summary>Las Actividades son contractuales. La bitácora del Centro no acredita su ejecución ni la zona.</summary>
public sealed record ConcurrenciaCentroDto(DateTime ConsultadoEnUtc, IReadOnlyList<PresenciaContratoDto> Presencias,
    IReadOnlyList<CoincidenciaActividades> PosiblesIncompatibilidades, bool HayMasCoincidencias,
    Guid? RevisionGuardadaId, int NumeroRevision, IReadOnlyList<ParActividades> ParesGuardados, bool EsSimulacion);

public sealed class ObtenerConcurrenciaCentroQueryHandler(IBitacoraAccesoQueryContext bitacora,
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario, TimeProvider reloj,
    ILectorMatrizConcurrencia matrices)
    : IRequestHandler<ObtenerConcurrenciaCentroQuery, ConcurrenciaCentroDto?>
{
    public async Task<ConcurrenciaCentroDto?> Handle(ObtenerConcurrenciaCentroQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct)
            || request.Matriz?.Count > MatrizConcurrenciaCentro.MaximoPares)
            return null;
        var simulacion = request.Matriz?.ToArray();
        if (simulacion?.Any(p => p.Primera == Guid.Empty || p.Segunda == Guid.Empty) == true)
            return null;

        var centro = request.CentroId;
        var dia = DiaDeNegocio.De(reloj.GetUtcNow());
        HashSet<Guid>? cartera = null;
        Guid? clienteEmpresarial = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<ConcurrenciaCentroDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await Visible(centro, dentro))
                return null;
            cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, dentro))?.ToHashSet();
            clienteEmpresarial = await matrices.ClienteEmpresarialAsync(centro, dentro);
            if (clienteEmpresarial is not { } empresa || cartera is not null && !cartera.Contains(empresa))
                return null;
            var guardada = await matrices.ActualAsync(centro, dentro);
            if (guardada is not null && (guardada.TenantId != propietario || guardada.CentroId != centro))
                return null;
            var pares = guardada?.Pares() ?? [];
            var reglas = simulacion ?? pares;
            if (simulacion is not null && !await matrices.TodasActivasAsync(
                MatrizConcurrenciaCentro.ActividadesDeParesNuevos(guardada, simulacion), dentro))
                return null;
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
                contratos.ContratosAcceso.Where(c => c.CentroId == centro && !c.EstaEliminado), alcance, dentro);
            var ids = visibles.Select(c => c.Id);
            // La comprobación de visibilidad ya fijó la instantánea. Aplicar el corte antes de elegir el último movimiento.
            var ahora = reloj.GetUtcNow().UtcDateTime;
            if (DiaDeNegocio.De(ahora) != dia)
                return null;
            var entradas = await PresentesAhora.EntradasAbiertas(bitacora, centro, ahora)
                .Where(e => ids.Contains(e.ContratoAccesoId))
                .Select(e => new { e.ContratoAccesoId, e.EmpresaContratistaId, e.OcurridoEnUtc }).ToListAsync(dentro);
            var presentes = entradas.Select(e => e.ContratoAccesoId).Distinct().ToList();
            var vigentes = await visibles.Where(c => presentes.Contains(c.Id)).AsNoTracking()
                .ToDictionaryAsync(c => c.Id, c => c.Estado == EstadoContratoAcceso.Activo && c.VigenteEn(dia), dentro);
            var actividades = (await contratos.ActividadesContrato.Where(a => presentes.Contains(a.ContratoAccesoId))
                .ToListAsync(dentro)).Where(a => a.EstaVigenteEn(dia)).ToLookup(a => a.ContratoAccesoId, a => a.ActividadId);
            var grupos = entradas.GroupBy(e => (e.ContratoAccesoId, e.EmpresaContratistaId))
                .OrderBy(g => g.Key.ContratoAccesoId).ThenBy(g => g.Key.EmpresaContratistaId)
                .Select(g => new PresenciaContratoDto(g.Key.ContratoAccesoId, g.Key.EmpresaContratistaId, g.Count(),
                    g.Min(e => e.OcurridoEnUtc), vigentes[g.Key.ContratoAccesoId],
                    actividades[g.Key.ContratoAccesoId].Distinct().Order().ToArray())).ToArray();

            // La Actividad se consulta para hoy. Una entrada anterior a medianoche no demuestra que ayer se exigiera.
            var inicio = DiaDeNegocio.InicioEnUtc(dia);
            // Una suspensión no demuestra la salida. Se muestran también sus posibles coincidencias hasta que salga.
            var franjas = grupos.SelectMany(g => g.ActividadesDelContrato.Select(a => new FranjaActividad(centro, null, g.ContratoAccesoId,
                    g.EmpresaContratistaId, a, g.PrimeraEntradaAbiertaUtc < inicio ? inicio : g.PrimeraEntradaAbiertaUtc, null)));
            const int maximo = 200;
            var coincidencias = ConcurrenciaActividades.Detectar(franjas, reglas, dentro).Take(maximo + 1).ToList();
            return new(ahora, grupos, coincidencias.Take(maximo).ToArray(), coincidencias.Count > maximo,
                guardada?.Id, guardada?.Revision ?? 0, pares, simulacion is not null);
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await Visible(centro, ct)
            || await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.De(reloj.GetUtcNow()) != dia)
            return null;
        return resultado;
    }

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
