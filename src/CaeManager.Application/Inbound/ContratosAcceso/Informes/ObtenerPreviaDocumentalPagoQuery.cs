using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// IN-33. Recuento parcial de requisitos de Empresa y Trabajadores confirmados con efecto de pago.
/// Nunca certifica el pago. No incluye maquinaria, vehículos ni salud. Sin acreditar no implica
/// que falte una subida en el Tenant TEC. La tolerancia de acceso se muestra por separado.
/// </summary>
public sealed record PreviaDocumentalPagoDto(DateOnly Dia, int Vigentes, int EnToleranciaDeAcceso,
    int Vencidos, int SinAcreditar, int PorRevalidar, int SinFecha);

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPreviaDocumentalPagoQuery(Guid CentroId, Guid ContratoAccesoId, Guid ParticipacionId)
    : IRequest<PreviaDocumentalPagoDto?>;

public sealed class ObtenerPreviaDocumentalPagoQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario,
    ISender mediador, IInvalidadorAlcance invalidador)
    : IRequestHandler<ObtenerPreviaDocumentalPagoQuery, PreviaDocumentalPagoDto?>
{
    public async Task<PreviaDocumentalPagoDto?> Handle(ObtenerPreviaDocumentalPagoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || !await PuedeConsultarAsync())
            return null;

        var actor = await usuario.ObtenerUsuarioActualIdAsync();
        var hoy = DiaDeNegocio.Hoy();
        var datos = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, [request.CentroId], hoy,
            cancellationToken, soloContrato: request.ContratoAccesoId, incluirAsignadosSinEvidencia: true);
        if (datos.SingleOrDefault() is not { } centro || centro.Contratos.SingleOrDefault() is not { } contrato)
            return null;

        var fila = ValoracionCumplimientoInbound.ValorarPorParticipacion(centro, hoy, paraPago: true)
            .SingleOrDefault(p => p.Participacion.Id == request.ParticipacionId);
        // El país de la primera Empresa contratista no determina exigencias de otra Empresa.
        if (fila is null || (contrato.PaisEmpresaContratista is not null
            && fila.Participacion.EmpresaContratistaId != contrato.EmpresaContratistaId))
            return null;

        var previa = Resumir(hoy, fila.Requisitos);
        invalidador.Invalidar();
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || !await PuedeConsultarAsync())
            return null;
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratosContext.ContratosAcceso, alcanceDatos, cancellationToken);
        if (!await visibles.AnyAsync(c => c.Id == request.ContratoAccesoId && c.CentroId == request.CentroId
                && c.Version == contrato.Version, cancellationToken)
            || await usuario.ObtenerUsuarioActualIdAsync() != actor || DiaDeNegocio.Hoy() != hoy)
            return null;
        return previa;

        async Task<bool> PuedeConsultarAsync()
        {
            if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)
                || !await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
                return false;
            var centros = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
            return centros is null || centros.Contains(request.CentroId);
        }
    }

    internal static PreviaDocumentalPagoDto Resumir(DateOnly hoy, IReadOnlyList<RequisitoDeSujetoInbound> requisitos)
    {
        int vigentes = 0, tolerancias = 0, vencidos = 0, sinAcreditar = 0, pendientes = 0, sinFecha = 0;
        foreach (var requisito in requisitos)
        {
            var valor = requisito.Valorado;
            if (requisito.ReservadoEnPrevision || valor.RevelaSalud || valor.NoAplica)
                continue;
            if (valor.HayRevalidacionPendiente && valor.TiposPorNivelBloqueado.Count == 0)
                pendientes++;
            else if (valor.Resultado.Estado == EstadoAptitudInbound.Apto)
                vigentes++;
            else if (valor.Resultado.Estado == EstadoAptitudInbound.EnTolerancia)
                tolerancias++;
            else if (valor.Resultado.Causa == CausaNoAptitudInbound.Vencido)
                vencidos++;
            else if (valor.Resultado.Causa == CausaNoAptitudInbound.SinFechaDeVencimiento)
                sinFecha++;
            else
                sinAcreditar++;
        }
        return new(hoy, vigentes, tolerancias, vencidos, sinAcreditar, pendientes, sinFecha);
    }
}
