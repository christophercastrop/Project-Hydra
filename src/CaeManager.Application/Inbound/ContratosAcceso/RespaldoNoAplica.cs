using CaeManager.Application.Documentos;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// El documento de respaldo de un «No aplica» (D-23), el mismo criterio al marcarlo y al cambiarlo al editar: un Documento
/// operativo (una versión sustituida o eliminada no respalda una autorización nueva) del Cliente empresarial del contrato,
/// que es quien autoriza la excepción y cuya autoridad ya se comprobó con <see cref="ContratoAccesoAutorizacion"/>. Vale el
/// Documento de ámbito Empresa de ese Cliente empresarial y el anclado a él por ClienteId. Un Documento de un Trabajador, de un
/// vehículo, de un Proyecto o de otra Empresa no vale. El criterio es el Cliente empresarial del contrato, no la cartera de
/// Empresas de quien marca: así el «No aplica» no enlaza un Documento ajeno al contrato ni sirve de oráculo de cuáles
/// existen, sin leer la cartera de Outbound ni salir del Tenant actual. Lo que no cumple el criterio responde lo mismo que lo
/// que no existe.
/// </summary>
public static class RespaldoNoAplica
{
    public static Task<bool> ValidoAsync(
        Guid documentoId, Guid clienteEmpresarialId, IDocumentosQueryContext documentosContext, CancellationToken cancellationToken) =>
        documentosContext.Documentos.Where(DocumentoOperativo.Expresion).AsNoTracking().AnyAsync(d =>
            d.Id == documentoId
            && (d.EmpresaId == clienteEmpresarialId || d.ClienteId == clienteEmpresarialId)
            && d.TrabajadorId == null && d.VehiculoId == null && d.ProyectoId == null,
            cancellationToken);
}
