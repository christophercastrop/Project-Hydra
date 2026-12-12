using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;

public sealed record CumplimientoInboundAFechaDto(EstadoAptitudInbound Estado, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento);

/// <summary>Último estado documental observado hasta el día pedido, en un contrato visible para quien alcanza el Tenant TCE entero.</summary>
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

        var hoy = DiaDeNegocio.Hoy(reloj);
        if (request.Fecha > hoy || request.TrabajadorOrigenId == Guid.Empty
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

        var contratoVisible = await contratos.AsNoTracking().Include(c => c.Participaciones).Include(c => c.HistorialVigencia)
            .SingleOrDefaultAsync(cancellationToken);
        // Hoy se exige la participación vigente. En días cerrados la baja la determina el historial,
        // incluso si la retirada se registró después con fecha retroactiva.
        if (contratoVisible is null || !contratoVisible.Participaciones.Any(p => p.Id == request.ParticipacionId
                && (request.Fecha < hoy || p.VigenteEn(hoy))
                && VigenciaCumplimientoInbound.ContabaSegunSeConocia(contratoVisible, p, request.Fecha)))
            return null;

        // En una sentencia previa a la lectura (READ COMMITTED). Una vez cerrado el día, basta esperar a
        // que confirme o revierta el escritor que ya tenía el cerrojo. Los siguientes solo escribirán hoy.
        if (request.Fecha < hoy)
            await contexto.EsperarRecalculoAsync(request.ContratoAccesoId);

        var desde = request.Fecha < hoy
            ? VigenciaCumplimientoInbound.InicioDelTramoAmpliado(contratoVisible, request.Fecha)
            : null;
        var trabajador = request.TrabajadorOrigenId ?? Guid.Empty;
        var estados = from contrato in contratos
                      join estado in contexto.EstadosCumplimientoInbound on contrato.Id equals estado.ContratoAccesoId
                      where estado.ParticipacionId == request.ParticipacionId && estado.TrabajadorOrigenId == trabajador
                          && estado.TipoDocumentoId == request.TipoDocumentoId
                      select estado;
        var historial = from estado in estados
                        join cambio in contexto.CambiosCumplimientoInbound on estado.Id equals cambio.EstadoCumplimientoId
                        where !estado.SoloEstadoActual && cambio.FechaEfecto <= request.Fecha
                            && (desde == null || cambio.FechaEfecto >= desde)
                        select new { cambio.Estado, cambio.Causa, cambio.Vencimiento, cambio.FechaEfecto, cambio.Revision };

        // shortcut: historial de requisitos de salud pendiente de decisión de producto (DN salud), sin historial fechado hasta entonces
        var resultados = request.Fecha == hoy
            ? historial.Concat(estados.Where(e => e.SoloEstadoActual)
                .Select(e => new { e.Estado, e.Causa, e.Vencimiento, FechaEfecto = hoy, e.Revision }))
            : historial;
        var ultimo = await resultados.OrderByDescending(c => c.FechaEfecto).ThenByDescending(c => c.Revision)
            .FirstOrDefaultAsync(cancellationToken);

        return ultimo?.Estado is { } estadoGuardado
            ? new(Enum.Parse<EstadoAptitudInbound>(estadoGuardado),
                ultimo.Causa is { } causa ? Enum.Parse<CausaNoAptitudInbound>(causa) : null, ultimo.Vencimiento)
            : null;
    }
}
