using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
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

        var trabajador = request.TrabajadorOrigenId ?? Guid.Empty;
        // La retirada escribe su propia transición sin estado (B-3), fechada el día en que se observa. Ese día puede ser
        // posterior al último día de derecho, así que además no hay estado fuera del fin pactado, del cierre real ni desde
        // el día de la retirada de la Participación (las cotas superiores de VigenteEn; las inferiores no se aplican aquí).
        var estados = from contrato in contratos
                      join estado in contexto.EstadosCumplimientoInbound on contrato.Id equals estado.ContratoAccesoId
                      where estado.ParticipacionId == request.ParticipacionId && estado.TrabajadorOrigenId == trabajador
                          && estado.TipoDocumentoId == request.TipoDocumentoId
                          && (contrato.FechaFin == null || request.Fecha <= contrato.FechaFin)
                          && (contrato.FechaCierreReal == null || request.Fecha <= contrato.FechaCierreReal)
                          && !contrato.Participaciones.Any(p => p.Id == estado.ParticipacionId && p.FechaRetirada <= request.Fecha)
                      select estado;
        var historial = from estado in estados
                        join cambio in contexto.CambiosCumplimientoInbound on estado.Id equals cambio.EstadoCumplimientoId
                        where !estado.SoloEstadoActual && cambio.FechaEfecto <= request.Fecha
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
