using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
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
/// Un Documento elegible como respaldo, con lo necesario para reconocerlo en la lista. <paramref name="VersionDelDia"/> es el
/// número que lleva su archivo de descarga entre los del mismo propietario, tipo y emisión (1 = sin sufijo, N ≥ 2 = <c>_vN</c>,
/// como en la cabecera y la pestaña Versiones del Documento 360): distingue dos Documentos del mismo tipo y la misma emisión
/// con el mismo número que el usuario ve al descargarlos (el Documento no guarda el nombre original del archivo ni cuándo se
/// subió).
/// </summary>
public sealed record RespaldoNoAplicaDto(
    Guid DocumentoId, string TipoDocumentoNombre, DateOnly FechaEmision, DateOnly? FechaVencimiento, int VersionDelDia);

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

        var clienteEmpresarialId = contrato.ClienteEmpresarialId;
        var documentos = await RespaldoNoAplica.Candidatos(clienteEmpresarialId, documentosContext).ToListAsync(cancellationToken);
        if (documentos.Count == 0)
            return [];

        // El historial del mismo día, sustituidas incluidas: numera cada candidato como su nombre de descarga.
        var emisiones = documentos.Select(d => d.FechaEmision).Distinct().ToList();
        var delMismoDia = await RespaldoNoAplica.Historial(clienteEmpresarialId, documentosContext)
            .Where(d => emisiones.Contains(d.FechaEmision))
            .ToListAsync(cancellationToken);

        var tipoIds = delMismoDia.Select(d => d.TipoDocumentoId).Concat(documentos.Select(d => d.TipoDocumentoId)).Distinct().ToList();
        var nombres = await tiposContext.TiposDocumento.AsNoTracking()
            .Where(t => tipoIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);
        string Nombre(Guid tipoId) => nombres.GetValueOrDefault(tipoId) ?? "Documento sin tipo";

        return documentos
            .OrderByDescending(d => d.FechaEmision)
            .ThenBy(d => Nombre(d.TipoDocumentoId), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(d => d.CreadoEnUtc)
            .ThenBy(d => d.Id)
            .Select(d => new RespaldoNoAplicaDto(
                d.Id, Nombre(d.TipoDocumentoId), d.FechaEmision, d.FechaVencimiento, VersionDelDia(d, delMismoDia, Nombre)))
            .ToList();
    }

    /// <summary>
    /// El número que lleva el archivo de descarga (<c>_vN</c>, <see cref="NombreArchivoDocumento.Suelto"/>), con el criterio de
    /// <c>ObtenerDocumentoPorIdQuery</c>: 1 más los Documentos del mismo propietario, del mismo tipo de nombre de archivo y de la
    /// misma emisión creados antes (a igual instante, el de Id menor). Cuenta las versiones sustituidas.
    /// </summary>
    private static int VersionDelDia(
        DocumentoDelClienteEmpresarial d, IReadOnlyList<DocumentoDelClienteEmpresarial> delMismoDia, Func<Guid, string> nombre) =>
        1 + delMismoDia.Count(o => o.Id != d.Id
            && o.FechaEmision == d.FechaEmision && o.EmpresaId == d.EmpresaId && o.ClienteEmpresarialId == d.ClienteEmpresarialId
            && (o.CreadoEnUtc < d.CreadoEnUtc || (o.CreadoEnUtc == d.CreadoEnUtc && o.Id.CompareTo(d.Id) < 0))
            && NombreArchivoDocumento.MismoTipo(nombre(o.TipoDocumentoId), nombre(d.TipoDocumentoId)));
}
