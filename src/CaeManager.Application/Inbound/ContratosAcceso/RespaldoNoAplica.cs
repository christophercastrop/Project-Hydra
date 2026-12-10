using CaeManager.Application.Documentos;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// El documento de respaldo de un «No aplica» (D-23), el mismo criterio al marcarlo, al cambiarlo al editar y al ofrecer
/// los que se pueden elegir: un Documento operativo (una versión sustituida o eliminada no respalda una autorización nueva)
/// del Cliente empresarial del contrato, que es quien autoriza la excepción y cuya autoridad ya se comprobó con
/// <see cref="ContratoAccesoAutorizacion"/>. Vale el Documento de ámbito Empresa de ese Cliente empresarial y el anclado a él
/// por ClienteId. Un Documento de un Trabajador, de un vehículo, de un Proyecto o de otra Empresa no vale. El criterio es el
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
    public static IQueryable<Documento> Candidatos(Guid clienteEmpresarialId, IDocumentosQueryContext documentosContext) =>
        documentosContext.Documentos.Where(DocumentoOperativo.Expresion).AsNoTracking().Where(d =>
            (d.EmpresaId == clienteEmpresarialId || d.ClienteId == clienteEmpresarialId)
            && d.TrabajadorId == null && d.VehiculoId == null && d.ProyectoId == null);

    public static Task<bool> ValidoAsync(
        Guid documentoId, Guid clienteEmpresarialId, IDocumentosQueryContext documentosContext, CancellationToken cancellationToken) =>
        Candidatos(clienteEmpresarialId, documentosContext).AnyAsync(d => d.Id == documentoId, cancellationToken);
}
