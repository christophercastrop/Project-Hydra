using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;

/// <summary>
/// Los Documentos que se pueden elegir como respaldo de un «No aplica» en un contrato de acceso del Tenant TCE (D-23; DL
/// 2026-12-10: el respaldo se elige entre los Documentos operativos ya existentes del Cliente empresarial del contrato, sin
/// subida nueva). Son exactamente los que <c>MarcarNoAplicaRequisitoCommand</c> y <c>EditarNoAplicaRequisitoCommand</c>
/// aceptan, porque los dos leen <see cref="RespaldoNoAplica.Candidatos"/>. Nula si el contrato no existe, si quien lee no puede
/// marcar sobre él o si el contrato está cerrado (Finalizado, Cancelado o Rechazado por su estado efectivo, el mismo criterio
/// con el que los Commands responden <see cref="NoAplicaRequisitoErrores.ContratoCerrado"/>), igual que si no existiera.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerRespaldosNoAplicaContratoQuery(Guid ContratoAccesoId) : IRequest<IReadOnlyList<RespaldoNoAplicaDto>?>;

/// <summary>
/// Un Documento elegible como respaldo, con lo necesario para reconocerlo en la lista. <paramref name="SubidoEl"/> es el día de
/// negocio en que se subió: distingue dos Documentos del mismo tipo con la misma fecha de emisión (el Documento no guarda el
/// nombre original del archivo).
/// </summary>
public sealed record RespaldoNoAplicaDto(
    Guid DocumentoId, string TipoDocumentoNombre, DateOnly FechaEmision, DateOnly? FechaVencimiento, DateOnly SubidoEl);

/// <summary>
/// <para>
/// <b>Autoridad.</b> La misma que para marcar: la capacidad de gestionar Inbound, el lado de gestión (un usuario de portal
/// recibe nulo) y el contrato visible por su Cliente empresarial (<see cref="ContratoAccesoAutorizacion"/>, la cartera). Lo
/// que se enseña son Documentos de ese Cliente empresarial: quien no puede marcar un «No aplica» en el contrato no los lista
/// por esta puerta. Todo es del Tenant TCE de la sesión; el filtro global de Tenant y la RLS acotan las filas.
/// </para>
/// <para>
/// <b>Orden.</b> El más reciente primero (fecha de emisión) y, a igual fecha, por nombre del tipo de documento.
/// </para>
/// </summary>
public class ObtenerRespaldosNoAplicaContratoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerRespaldosNoAplicaContratoQuery, IReadOnlyList<RespaldoNoAplicaDto>?>
{
    public async Task<IReadOnlyList<RespaldoNoAplicaDto>?> Handle(
        ObtenerRespaldosNoAplicaContratoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return null;
        // En un contrato cerrado no se marca ni se edita (los Commands lo rechazan): no se ofrece nada que elegir.
        if (contrato.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado)
            return null;

        var documentos = await RespaldoNoAplica.Candidatos(contrato.ClienteEmpresarialId, documentosContext)
            .Select(d => new { d.Id, d.TipoDocumentoId, d.FechaEmision, d.FechaVencimiento, d.CreadoEnUtc })
            .ToListAsync(cancellationToken);

        var tipoIds = documentos.Select(d => d.TipoDocumentoId).Distinct().ToList();
        var nombres = tipoIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await tiposContext.TiposDocumento.AsNoTracking()
                .Where(t => tipoIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        // A igual emisión y tipo, el subido antes va primero: la pantalla numera por este orden los que no se distinguen de otra
        // forma, y un Documento nuevo no cambia el número de los que ya estaban.
        return documentos
            .OrderByDescending(d => d.FechaEmision)
            .ThenBy(d => nombres.GetValueOrDefault(d.TipoDocumentoId) ?? "Documento sin tipo", StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(d => d.CreadoEnUtc)
            .ThenBy(d => d.Id)
            .Select(d => new RespaldoNoAplicaDto(
                d.Id, nombres.GetValueOrDefault(d.TipoDocumentoId) ?? "Documento sin tipo", d.FechaEmision, d.FechaVencimiento,
                DiaDeNegocio.De(d.CreadoEnUtc)))
            .ToList();
    }
}
