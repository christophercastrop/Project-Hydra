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
/// bloquean (<see cref="SinEstadoFinal"/>);</item>
/// <item>y está vinculado con esa Empresa: es su <see cref="ContratoAcceso.EmpresaContratistaId"/> y el contrato tiene
/// <see cref="ContratoAcceso.TenantContratistaId"/>, o tiene una participación Activa, no eliminada, de esa Empresa con
/// <see cref="ParticipacionContratoAcceso.TenantContratistaId"/>. Una participación Retirada o Anulada no bloquea por sí
/// misma; pero si es la de la Empresa contratista del contrato y el contrato sigue vinculado, bloquea la rama del contrato,
/// porque el vínculo del contrato se hizo por su CIF.</item>
/// </list>
/// <para>
/// La referencia del atajo «vincular como en el contrato» (<see cref="ReferenciaDelAtajo"/>, DECISION_LOG 2026-12-06,
/// «Solo vigentes») es un subconjunto de este criterio: el mismo estado y solo la rama del contrato, sin la de participación.
/// La rama de participación bloquea el CIF, pero no da referencia: el atajo copia el
/// <see cref="ContratoAcceso.TenantContratistaId"/> del contrato, que es el de su Empresa contratista, y en un contrato de
/// otra Empresa contratista sería el Tenant TEC de esa otra. Como el estado y la rama del contrato salen de las mismas
/// expresiones, un contrato que puede servir de referencia es siempre uno que bloquea el CIF de su Empresa contratista.
/// Mientras exista, la guarda del CIF no deja cambiarlo, y el Tenant TEC que se copia corresponde al CIF con que se vinculó
/// la referencia. Dos residuales que esta regla no cubre: un CIF cambiado antes de que existiera la guarda (#198), y un
/// contrato que el atajo anterior a esta regla (entre la #185 y la decisión del 2026-12-06) vinculó copiando el Tenant TEC
/// de una referencia ya finalizada cuyo CIF se había corregido; ese contrato, si sigue vigente, sirve hoy de referencia. La
/// consulta que los detecta en los datos, de solo lectura, está en la issue #206.
/// </para>
/// </summary>
public static class ContratoVinculadoSinFinalizar
{
    /// <summary>El contrato no está en un estado final según <see cref="ContratoAcceso.EstadoEfectivo"/>.</summary>
    public static Expression<Func<ContratoAcceso, bool>> SinEstadoFinal { get; } = c =>
        c.Estado == EstadoContratoAcceso.PendienteDeConfirmar
        || ((c.Estado == EstadoContratoAcceso.Activo || c.Estado == EstadoContratoAcceso.Suspendido) && c.FechaCierreReal == null);

    /// <summary>El criterio completo de la guarda del CIF: sin estado final y vinculado por el contrato o por una participación.</summary>
    public static Expression<Func<ContratoAcceso, bool>> ConEmpresaContratista(Guid empresaId) =>
        Y(SinEstadoFinal, O(VinculadoPorElContrato(empresaId), VinculadoPorUnaParticipacion(empresaId)));

    /// <summary>
    /// La referencia del atajo: sin estado final y vinculado por el propio contrato, con <paramref name="empresaId"/> como su
    /// Empresa contratista. Una participación vinculada no sirve: el atajo copia el <see cref="ContratoAcceso.TenantContratistaId"/>
    /// del contrato, que es el de su Empresa contratista.
    /// </summary>
    public static Expression<Func<ContratoAcceso, bool>> ReferenciaDelAtajo(Guid empresaId) =>
        Y(SinEstadoFinal, VinculadoPorElContrato(empresaId));

    /// <summary>
    /// Sin estado final, vinculado, con algún límite de Trabajadores y con la Empresa como subcontratista activa. Su CIF dice
    /// qué Trabajadores cuentan con ella y cuáles con la Empresa contratista, y desde este Tenant no se ven: cambiarlo podría
    /// dejar superado un límite sin saberlo.
    /// </summary>
    public static Expression<Func<ContratoAcceso, bool>> ConSubcontratistaYLimite(Guid empresaId) =>
        Y(SinEstadoFinal, c =>
            c.TenantContratistaId != null
            && (c.CupoTrabajadores != null || c.CupoTrabajadoresSubcontratista != null)
            && c.Participaciones.Any(p =>
                !p.EstaEliminado
                && p.EmpresaContratistaId == empresaId
                && p.ParticipacionPadreId != null
                && p.Estado == EstadoParticipacionContrato.Activa));

    /// <summary>
    /// Contratos identificables por Participación. La portería comprueba además la empleadora por CIF en el Tenant TEC,
    /// incluso si no participa. La vista previa advierte de ese caso sin atribuirlo a un contrato por el nombre de la Empresa.
    /// Aquí se exige alguna de las Empresas en una participación Activa (la primera la
    /// crea el alta del contrato), esté o no vinculada con su Tenant TEC, y sin estado final. Un Activo con cierre real posterior a
    /// <paramref name="hoy"/> también cuenta: da acceso hasta ese día.
    /// </summary>
    public static Expression<Func<ContratoAcceso, bool>> QueDependenDeLasEmpresas(IReadOnlyCollection<Guid> empresaIds, DateOnly hoy) =>
        Y(O(SinEstadoFinal, c => c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal > hoy), c =>
            c.Participaciones.Any(p =>
                !p.EstaEliminado
                && empresaIds.Contains(p.EmpresaContratistaId)
                && p.Estado == EstadoParticipacionContrato.Activa));

    private static Expression<Func<ContratoAcceso, bool>> VinculadoPorElContrato(Guid empresaId) => c =>
        c.EmpresaContratistaId == empresaId && c.TenantContratistaId != null;

    private static Expression<Func<ContratoAcceso, bool>> VinculadoPorUnaParticipacion(Guid empresaId) => c =>
        c.Participaciones.Any(p =>
            !p.EstaEliminado
            && p.EmpresaContratistaId == empresaId
            && p.Estado == EstadoParticipacionContrato.Activa
            && p.TenantContratistaId != null);

    private static Expression<Func<ContratoAcceso, bool>> Y(
        Expression<Func<ContratoAcceso, bool>> izquierda, Expression<Func<ContratoAcceso, bool>> derecha) =>
        Combinar(izquierda, derecha, Expression.AndAlso);

    private static Expression<Func<ContratoAcceso, bool>> O(
        Expression<Func<ContratoAcceso, bool>> izquierda, Expression<Func<ContratoAcceso, bool>> derecha) =>
        Combinar(izquierda, derecha, Expression.OrElse);

    // Un solo parámetro para las dos mitades: EF traduce el árbol resultante como si se hubiera escrito en una lambda.
    private static Expression<Func<ContratoAcceso, bool>> Combinar(
        Expression<Func<ContratoAcceso, bool>> izquierda, Expression<Func<ContratoAcceso, bool>> derecha,
        Func<Expression, Expression, BinaryExpression> operador)
    {
        var parametro = izquierda.Parameters[0];
        var cuerpoDerecho = new SustituirParametro(derecha.Parameters[0], parametro).Visit(derecha.Body);
        return Expression.Lambda<Func<ContratoAcceso, bool>>(operador(izquierda.Body, cuerpoDerecho), parametro);
    }

    private sealed class SustituirParametro(ParameterExpression original, ParameterExpression sustituto) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == original ? sustituto : node;
    }
}
