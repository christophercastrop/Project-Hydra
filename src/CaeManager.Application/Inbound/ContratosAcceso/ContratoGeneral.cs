using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Lo común de las escrituras sobre un contrato general del Centro. Cada Empresa contratista asignada tiene su propia fila
/// <see cref="ContratoAcceso"/>, y todas comparten <see cref="ContratoAcceso.ContratoGeneralId"/>, fechas, condiciones y nombre.
/// </summary>
internal static class ContratoGeneral
{
    private const string ViolacionDeUnicidad = "23505";

    /// <summary>
    /// Lleva a las demás filas abiertas el fin, las condiciones y el nombre de la que se acaba de editar. Quien llama tiene la
    /// vigencia del Centro bloqueada (<c>ReleerParaTransicionAsync</c>) y guarda después, en la misma transacción. Lanza lo que
    /// lance el dominio si alguna fila no admite el cambio: entonces no cambia ninguna.
    /// </summary>
    public static async Task PropagarAsync(ContratoAcceso editado, OrigenCambioVigencia origen, Guid usuarioId, DateTime ahoraUtc,
        IContratoAccesoRepository repositorio, CancellationToken cancellationToken)
    {
        if (editado.ContratoGeneralId is not { } generalId)
            return;
        foreach (var fila in await repositorio.ReleerAbiertosDelGeneralAsync(generalId, editado.Id, cancellationToken))
            fila.AdoptarTerminosDelGeneral(editado, origen, usuarioId, ahoraUtc);
    }

    /// <summary>
    /// Si la Empresa contratista tiene en el Centro otro contrato sin cerrar ni vencer: entonces hace falta el nombre para
    /// distinguirlos.
    /// </summary>
    public static Task<bool> HayOtroVigenteAsync(IQueryable<ContratoAcceso> contratos, Guid centroId, Guid empresaContratistaId,
        Guid? salvo, DateOnly hoy, CancellationToken cancellationToken) =>
        contratos.AnyAsync(c => c.CentroId == centroId && c.EmpresaContratistaId == empresaContratistaId && c.Id != salvo
            && c.FechaCierreReal == null
            && (c.Estado == EstadoContratoAcceso.PendienteDeConfirmar || c.Estado == EstadoContratoAcceso.Activo
                || c.Estado == EstadoContratoAcceso.Suspendido)
            && (c.FechaFin == null || c.FechaFin >= hoy), cancellationToken);

    /// <summary>
    /// Guarda y responde como error de negocio los dos choques de la base: otro contrato general del Centro en esas fechas
    /// (<c>EX_ContratosAcceso_GeneralUnicoPorCentro</c>) y la misma Empresa contratista dos veces en él
    /// (<c>UX_ContratosAcceso_EmpresaEnGeneral</c>).
    /// </summary>
    public static async Task<Error?> GuardarAsync(ContratoAcceso contrato, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException ex) when (contrato.ContratoGeneralId is not null && RetirarConFechaContrato.EsSolape(ex))
        {
            return ContratoAccesoErrores.GeneralYaExiste;
        }
        catch (DbUpdateException ex) when (contrato.ContratoGeneralId is { } general && general != contrato.Id
            && ex.InnerException is DbException { SqlState: ViolacionDeUnicidad })
        {
            return ContratoAccesoErrores.EmpresaYaEnGeneral;
        }
    }
}
