using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

public sealed record CumplimientoInboundAFechaDto(EstadoAptitudInbound Estado, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento);

/// <summary>Último estado observado en el día de negocio pedido, en un contrato visible para quien alcanza el Tenant TCE entero.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerCumplimientoInboundAFechaQuery(Guid ContratoAccesoId, Guid ParticipacionId,
    Guid? TrabajadorOrigenId, Guid TipoDocumentoId, DateOnly Fecha) : IRequest<CumplimientoInboundAFechaDto?>;

public sealed class ObtenerCumplimientoInboundAFechaQueryHandler(IEstadoCumplimientoInboundQueryContext contexto,
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound, TimeProvider reloj)
    : IRequestHandler<ObtenerCumplimientoInboundAFechaQuery, CumplimientoInboundAFechaDto?>
{
    public async Task<CumplimientoInboundAFechaDto?> Handle(ObtenerCumplimientoInboundAFechaQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return null;

        if (request.TrabajadorOrigenId == Guid.Empty
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        // shortcut: la consulta a fecha solo para quien alcanza el Tenant TCE entero, por prudencia: el estado materializado incorpora «No apto» de otros contratos del Centro, que hoy comparten Cliente empresarial por la FK (TenantId, CentroId, ClienteEmpresarialId) y con él la visibilidad; abrirlo a la Asignación de Cartera cuando haya un consumidor con cartera, comprobando que esa FK sigue vigente
        if (!await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken))
            return null;

        var centros = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        var contratos = contratosContext.ContratosAcceso.Where(c => c.Id == request.ContratoAccesoId);
        if (centros is not null)
            contratos = contratos.Where(c => centros.Contains(c.CentroId));
        contratos = await ContratoAccesoAutorizacion.VisiblesAsync(contratos, alcanceDatos, cancellationToken);

        if (!await contratos.AnyAsync(cancellationToken))
            return null;

        return await contexto.EnLecturaConfirmadaAsync<CumplimientoInboundAFechaDto?>(async ct =>
        {
            await contexto.EsperarRecalculoAsync(request.ContratoAccesoId);
            var hoy = DiaDeNegocio.Hoy(reloj);
            if (request.Fecha > hoy)
                return null;

            // Una retirada o un cierre solo surten efecto en el historial al procesar la baja.
            var visibles = contratos.Where(c => !c.EstaEliminado && c.FechaInicio <= request.Fecha
                && c.Participaciones.Any(p => p.Id == request.ParticipacionId && !p.EstaEliminado
                    && p.TenantContratistaId != null && p.FechaAlta <= request.Fecha
                    && (p.Estado == EstadoParticipacionContrato.Activa || p.Estado == EstadoParticipacionContrato.Retirada)));

            var vigencia = await contexto.VigenciasCumplimientoInbound.AsNoTracking()
                .Where(v => v.ContratoAccesoId == request.ContratoAccesoId && v.FechaEfecto <= request.Fecha)
                .OrderByDescending(v => v.FechaEfecto).ThenByDescending(v => v.Revision).FirstOrDefaultAsync(ct);
            if (vigencia is null || !vigencia.Cubre(request.Fecha))
                return null;

            var trabajador = request.TrabajadorOrigenId ?? Guid.Empty;
            var estados = from contrato in visibles
                          join estado in contexto.EstadosCumplimientoInbound on contrato.Id equals estado.ContratoAccesoId
                          where estado.ParticipacionId == request.ParticipacionId && estado.TrabajadorOrigenId == trabajador
                              && estado.TipoDocumentoId == request.TipoDocumentoId
                          select estado;
            var historial = from estado in estados
                            join cambio in contexto.CambiosCumplimientoInbound on estado.Id equals cambio.EstadoCumplimientoId
                            where !estado.SoloEstadoActual && cambio.FechaEfecto >= vigencia.InicioCobertura
                                && cambio.FechaEfecto <= request.Fecha
                            select new { cambio.Estado, cambio.Causa, cambio.Vencimiento, cambio.FechaEfecto, cambio.Revision };

            var resultados = request.Fecha == hoy
                ? historial.Concat(estados.Where(e => e.SoloEstadoActual)
                    .Select(e => new { e.Estado, e.Causa, e.Vencimiento, FechaEfecto = hoy, e.Revision }))
                : historial;
            var ultimo = await resultados.OrderByDescending(c => c.FechaEfecto).ThenByDescending(c => c.Revision)
                .FirstOrDefaultAsync(ct);

            return ultimo?.Estado is { } estadoGuardado
                ? new CumplimientoInboundAFechaDto(Enum.Parse<EstadoAptitudInbound>(estadoGuardado),
                    ultimo.Causa is { } causa ? Enum.Parse<CausaNoAptitudInbound>(causa) : null, ultimo.Vencimiento)
                : null;
        }, cancellationToken);
    }
}
