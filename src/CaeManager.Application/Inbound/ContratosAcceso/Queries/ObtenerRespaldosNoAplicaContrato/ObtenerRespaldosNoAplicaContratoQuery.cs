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
/// número que le da la pestaña Versiones del Documento 360 entre los del mismo propietario, mismo <c>TipoDocumentoId</c> y
/// misma emisión (1 = sin sufijo, N ≥ 2 = <c>_vN</c>, <see cref="NombreArchivoDocumento.OrdinalMismoDia"/>): distingue dos
/// Documentos del mismo tipo y la misma emisión con el número que el usuario ve en esa pestaña (el Documento no guarda el
/// nombre original del archivo ni cuándo se subió).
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

        // El historial del mismo día, sustituidas incluidas: numera cada candidato como la pestaña Versiones del Documento 360.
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
                d.Id, Nombre(d.TipoDocumentoId), d.FechaEmision, d.FechaVencimiento, VersionDelDia(d, delMismoDia)))
            .ToList();
    }

    /// <summary>
    /// El número de la pestaña Versiones del Documento 360 (<c>ObtenerFichaDocumento360Query</c>): su grupo es el del mismo
    /// <c>TipoDocumentoId</c> y el mismo propietario (aquí, la misma Empresa o el mismo anclaje por Cliente empresarial; Trabajador,
    /// vehículo y Proyecto ya son nulos), versiones sustituidas incluidas, y el número lo da
    /// <see cref="NombreArchivoDocumento.OrdinalMismoDia"/>, el mismo cálculo que usa esa pestaña.
    /// </summary>
    private static int VersionDelDia(DocumentoDelClienteEmpresarial d, IReadOnlyList<DocumentoDelClienteEmpresarial> delMismoDia) =>
        NombreArchivoDocumento.OrdinalMismoDia(
            d.Id, d.FechaEmision, d.CreadoEnUtc,
            delMismoDia
                .Where(o => o.TipoDocumentoId == d.TipoDocumentoId && o.EmpresaId == d.EmpresaId
                    && o.ClienteEmpresarialId == d.ClienteEmpresarialId)
                .Select(o => (o.Id, o.FechaEmision, o.CreadoEnUtc)));
}
