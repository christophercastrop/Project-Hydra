using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Lo común de las escrituras sobre un contrato general del Centro. Cada Empresa contratista asignada tiene su propia fila
/// <see cref="ContratoAcceso"/>, y todas comparten <see cref="ContratoAcceso.ContratoGeneralId"/>, vigencia común, condiciones y nombre.
/// </summary>
internal static class ContratoGeneral
{
    private const string ViolacionDeUnicidad = "23505";
    private const string UnaVezPorEmpresa = "UX_ContratosAcceso_EmpresaEnGeneral";
    private const string UnicoPorCentro = "EX_ContratosAcceso_GeneralUnicoPorCentro";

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
    /// Si quitar el nombre dejaría sin distinguir dos contratos de alguna Empresa contratista: en un contrato general el nombre es
    /// de todas sus filas abiertas, no solo de la que se edita.
    /// </summary>
    public static async Task<bool> NombreNecesarioAsync(IQueryable<ContratoAcceso> contratos, ContratoAcceso editado, DateOnly hoy,
        CancellationToken cancellationToken)
    {
        if (await HayOtroVigenteAsync(contratos, editado.CentroId, editado.EmpresaContratistaId, editado.Id, hoy, cancellationToken))
            return true;
        if (editado.ContratoGeneralId is not { } generalId)
            return false;
        var hermanas = await contratos
            .Where(c => c.ContratoGeneralId == generalId && c.Id != editado.Id && c.FechaCierreReal == null
                && (c.Estado == EstadoContratoAcceso.PendienteDeConfirmar || c.Estado == EstadoContratoAcceso.Activo
                    || c.Estado == EstadoContratoAcceso.Suspendido))
            .Select(c => new { c.Id, c.EmpresaContratistaId })
            .ToListAsync(cancellationToken);
        foreach (var fila in hermanas)
        {
            if (await HayOtroVigenteAsync(contratos, editado.CentroId, fila.EmpresaContratistaId, fila.Id, hoy, cancellationToken))
                return true;
        }
        return false;
    }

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
        catch (DbUpdateException ex) when (contrato.ContratoGeneralId is not null && RetirarConFechaContrato.EsSolape(ex)
            && ex.InnerException?.Data["ConstraintName"] is UnicoPorCentro)
        {
            return ContratoAccesoErrores.GeneralYaExiste;
        }
        catch (DbUpdateException ex) when (contrato.ContratoGeneralId is { } general && general != contrato.Id
            && ex.InnerException is DbException { SqlState: ViolacionDeUnicidad } causa
            && causa.Data["ConstraintName"] is UnaVezPorEmpresa)
        {
            return ContratoAccesoErrores.EmpresaYaEnGeneral;
        }
    }
}
