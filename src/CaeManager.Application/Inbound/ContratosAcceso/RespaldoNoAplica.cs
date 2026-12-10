using CaeManager.Application.Documentos;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// El documento de respaldo de un «No aplica» (D-23), el mismo criterio al marcarlo, al cambiarlo al editar y al ofrecer
/// los que se pueden elegir: un Documento operativo (una versión sustituida o eliminada no respalda una autorización nueva)
/// del Cliente empresarial del contrato, que es quien autoriza la excepción y cuya autoridad ya se comprobó con
/// <see cref="ContratoAccesoAutorizacion"/>. Vale el Documento de ámbito Empresa de ese Cliente empresarial y el anclado a él
/// por ClienteId, y solo si tiene archivo: un registro sin archivo (referencia nula, vacía o de solo espacios) no acredita la autorización (D-23 pide un PDF firmado o un
/// correo). Un Documento de un Trabajador, de un vehículo, de un Proyecto o de otra Empresa no vale. El criterio es el
/// Cliente empresarial del contrato, no la cartera de Empresas de quien marca: así el «No aplica» no enlaza un Documento
/// ajeno al contrato ni sirve de oráculo de cuáles existen, sin leer la cartera de Outbound ni salir del Tenant actual. Lo
/// que no cumple el criterio responde lo mismo que lo que no existe.
/// </summary>
public static class RespaldoNoAplica
{
    /// <summary>
    /// Los Documentos que pueden respaldar un «No aplica» de un contrato de este Cliente empresarial: los que
    /// <see cref="ValidoAsync"/> acepta y los que la pantalla ofrece para elegir son la misma consulta.
    /// </summary>
    public static IQueryable<DocumentoDelClienteEmpresarial> Candidatos(Guid clienteEmpresarialId, IDocumentosQueryContext documentosContext) =>
        DelClienteEmpresarial(
            clienteEmpresarialId,
            documentosContext.Documentos.Where(DocumentoOperativo.Expresion).Where(d => !string.IsNullOrWhiteSpace(d.ArchivoUrl)));

    /// <summary>
    /// Todos los Documentos de ámbito Empresa del Cliente empresarial, con las versiones sustituidas: el historial con el que
    /// la pestaña Versiones del Documento 360 numera cada archivo (<c>_vN</c>). No respalda nada por sí mismo; para eso está <see cref="Candidatos"/>.
    /// </summary>
    public static IQueryable<DocumentoDelClienteEmpresarial> Historial(Guid clienteEmpresarialId, IDocumentosQueryContext documentosContext) =>
        DelClienteEmpresarial(clienteEmpresarialId, documentosContext.Documentos);

    public static Task<bool> ValidoAsync(
        Guid documentoId, Guid clienteEmpresarialId, IDocumentosQueryContext documentosContext, CancellationToken cancellationToken) =>
        Candidatos(clienteEmpresarialId, documentosContext).AnyAsync(d => d.Id == documentoId, cancellationToken);

    // El único punto que lee el anclaje legacy Documento.ClienteId (la Empresa en posición de Cliente empresarial): lo
    // proyecta con su nombre canónico y filtra sobre la proyección.
    private static IQueryable<DocumentoDelClienteEmpresarial> DelClienteEmpresarial(Guid clienteEmpresarialId, IQueryable<Documento> documentos) =>
        documentos.AsNoTracking()
            .Where(d => d.TrabajadorId == null && d.VehiculoId == null && d.ProyectoId == null)
            .Select(d => new DocumentoDelClienteEmpresarial
            {
                Id = d.Id,
                TipoDocumentoId = d.TipoDocumentoId,
                EmpresaId = d.EmpresaId,
                ClienteEmpresarialId = d.ClienteId,
                FechaEmision = d.FechaEmision,
                FechaVencimiento = d.FechaVencimiento,
                CreadoEnUtc = d.CreadoEnUtc,
            })
            .Where(d => d.EmpresaId == clienteEmpresarialId || d.ClienteEmpresarialId == clienteEmpresarialId);
}

/// <summary>
/// Un Documento de ámbito Empresa de un Cliente empresarial, con lo que identifica su archivo: propietario (la Empresa o el
/// anclaje por Cliente empresarial), tipo, emisión y creación.
/// </summary>
public sealed class DocumentoDelClienteEmpresarial
{
    public Guid Id { get; init; }
    public Guid TipoDocumentoId { get; init; }
    public Guid? EmpresaId { get; init; }
    public Guid? ClienteEmpresarialId { get; init; }
    public DateOnly FechaEmision { get; init; }
    public DateOnly? FechaVencimiento { get; init; }
    public DateTime CreadoEnUtc { get; init; }
}
