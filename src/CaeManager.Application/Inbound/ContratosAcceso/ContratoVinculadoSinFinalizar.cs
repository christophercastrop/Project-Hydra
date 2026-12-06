using System.Linq.Expressions;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// El criterio de <see cref="Empresas.IUsoCifEmpresaContratista"/> (DECISION_LOG 2026-12-05), como expresión para que la
/// implementación lo traduzca a SQL y los tests lo evalúen en memoria con el mismo texto. Un contrato bloquea el CIF de
/// la Empresa editada cuando:
/// <list type="bullet">
/// <item>no está en un estado final según <see cref="ContratoAcceso.EstadoEfectivo"/>: Pendiente de confirmar, o Activo o
/// Suspendido sin cierre real (con cierre real su estado efectivo es Finalizado). Finalizado, Cancelado y Rechazado no
/// bloquean;</item>
/// <item>y está vinculado con esa Empresa: es su <see cref="ContratoAcceso.EmpresaContratistaId"/> y el contrato tiene
/// <see cref="ContratoAcceso.TenantContratistaId"/>, o tiene una participación Activa, no eliminada, de esa Empresa con
/// <see cref="ParticipacionContratoAcceso.TenantContratistaId"/>. Una participación Retirada o Anulada no bloquea por sí
/// misma; pero si es la de la Empresa contratista del contrato y el contrato sigue vinculado, bloquea la rama del contrato,
/// porque el vínculo del contrato se hizo por su CIF.</item>
/// </list>
/// </summary>
public static class ContratoVinculadoSinFinalizar
{
    public static Expression<Func<ContratoAcceso, bool>> ConEmpresaContratista(Guid empresaId) => c =>
        (c.Estado == EstadoContratoAcceso.PendienteDeConfirmar
         || ((c.Estado == EstadoContratoAcceso.Activo || c.Estado == EstadoContratoAcceso.Suspendido) && c.FechaCierreReal == null))
        && ((c.EmpresaContratistaId == empresaId && c.TenantContratistaId != null)
            || c.Participaciones.Any(p =>
                !p.EstaEliminado
                && p.EmpresaContratistaId == empresaId
                && p.Estado == EstadoParticipacionContrato.Activa
                && p.TenantContratistaId != null));
}
