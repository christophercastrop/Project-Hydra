using CaeManager.Application.Operaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Operaciones;

/// <inheritdoc cref="IResponsabilidadInbound" />
public class ResponsabilidadInbound(CaeManagerDbContext dbContext) : IResponsabilidadInbound, ICoberturaGestionInbound
{
    /// <summary>
    /// El rol que se guarda en la cartera. Fijo, como en <see cref="CatalogoIncorporacionCartera"/>: la responsabilidad
    /// Inbound es de un Gestor CAE, y ningún llamante elige el rol de una cartera emitida aquí.
    /// </summary>
    private const string RolResponsable = Roles.GestorCae;

    private static readonly System.Linq.Expressions.Expression<Func<AsignacionOperacion, bool>> OperacionDelTenantEntero = o =>
        o.AmbitoRelacionClienteId == null && o.AmbitoCentroId == null
        && o.AmbitoProyectoId == null && o.AmbitoTrabajadorId == null;

    // Q25. Para retirar una capacidad de todo el Tenant solo cuenta la cobertura del Tenant entero.
    // Una cartera interna sin rol hereda el de la cuenta local. La externa lleva el rol efectivo explícito.
    public Task<bool> HayGestorAsync(Guid propietarioTenantId, DateTime ahora, CancellationToken ct)
    {
        // La baja inhabilita a la cuenta interna aunque conserve la cartera. Un bloqueo temporal no cambia la cobertura.
        var limiteDesactivada = new DateTimeOffset(ahora).Add(ApplicationUser.UmbralDeCuentaDesactivada);
        var cuentasActivas = dbContext.Users.Where(u => u.TenantId == propietarioTenantId && u.FechaBajaUtc == null
            && (u.LockoutEnd == null || u.LockoutEnd <= limiteDesactivada));
        var conRolLocal = from ur in dbContext.UserRoles
                          join r in dbContext.Roles on ur.RoleId equals r.Id
                          where r.Name == RolResponsable
                          select ur.UserId;

        return (
         from c in dbContext.AsignacionesCartera.Where(CatalogoIncorporacionCartera.CarteraDelTenantEntero)
         join o in dbContext.AsignacionesOperacion.Where(OperacionDelTenantEntero) on c.AsignacionOperacionId equals o.Id
         where o.Servicio == ServicioCae.Inbound
               && o.PropietarioTenantId == propietarioTenantId && c.PropietarioTenantId == propietarioTenantId
               && o.OperadorTenantId == c.OperadorTenantId
               && o.Estado == EstadoAsignacion.Vigente && c.Estado == EstadoAsignacion.Vigente
               && o.VigenciaDesde <= ahora && (o.VigenciaHasta == null || ahora < o.VigenciaHasta)
               && c.VigenciaDesde <= ahora && (c.VigenciaHasta == null || ahora < c.VigenciaHasta)
               && (o.OperadorTenantId != propietarioTenantId
                   ? !o.EsRaiz && FuncionAmparoInbound.Ampara(o.Id) && c.Rol == RolResponsable
                   : cuentasActivas.Any(u => u.Id == c.UsuarioId)
                     && (c.Rol == RolResponsable || (c.Rol == null && conRolLocal.Contains(c.UsuarioId))))
         select c.Id).AnyAsync(ct);
    }

    public Task<bool> TieneOperacionVigenteAsync(
        Guid operadorTenantId, Guid propietarioTenantId, CancellationToken cancellationToken = default) =>
        OperacionesVigentes(operadorTenantId, propietarioTenantId, DateTime.UtcNow).AnyAsync(cancellationToken);

    public async Task<ResultadoAsignacionResponsabilidadInbound> AsignarAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, Guid actorUsuarioId,
        CancellationToken cancellationToken = default)
    {
        var ahora = DateTime.UtcNow;

        // Entre varias, la misma elección determinista que TenantsBeneficiariosAutorizados.OperacionInboundQueAutorizaAsync.
        var operacion = await OperacionesVigentes(operadorTenantId, propietarioTenantId, ahora)
            .OrderByDescending(o => o.VigenciaDesde)
            .ThenBy(o => o.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (operacion is null)
            return ResultadoAsignacionResponsabilidadInbound.SinOperacionVigente;

        // Una viva (Vigente, Programada o Suspendida) del mismo Gestor CAE bajo esa operación ya lo hace responsable:
        // no se abre otra al lado ni se reescribe la que hay (usuario, rol y ámbito de una cartera son inmutables).
        var yaAsignada = await (
            from c in dbContext.AsignacionesCartera
            join o in dbContext.AsignacionesOperacion on c.AsignacionOperacionId equals o.Id
            where o.Servicio == ServicioCae.Inbound
                  && o.Id == operacion.Id
                  && c.UsuarioId == gestorUsuarioId
                  && c.Estado != EstadoAsignacion.Cerrada
            select c.Id)
            .AnyAsync(cancellationToken);
        if (yaAsignada)
            return ResultadoAsignacionResponsabilidadInbound.YaAsignada;

        // Sin marca de principal: en Inbound no la lee nadie y su relevo emitiría filas de Outbound.
        dbContext.AsignacionesCartera.Add(AsignacionCartera.Externa(
            operacion, gestorUsuarioId, RolResponsable, AmbitoAsignacion.Universal,
            ahora, vigenciaHasta: null, ahora, actorUsuarioId));
        return ResultadoAsignacionResponsabilidadInbound.Asignada;
    }

    /// <summary>
    /// La Asignación de Operación Inbound externa de este Operador CAE sobre este Tenant TCE: vigente en estado y fechas,
    /// del Tenant entero (Q25, PR-1) y amparada por la línea Inbound vigente del Tenant TCE (<see cref="FuncionAmparoInbound"/>).
    /// </summary>
    private IQueryable<AsignacionOperacion> OperacionesVigentes(Guid operadorTenantId, Guid propietarioTenantId, DateTime ahora) =>
        OperacionesVigentes(operadorTenantId, ahora).Where(o => o.PropietarioTenantId == propietarioTenantId);

    public async Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerAsignablesAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default) =>
        await (from t in dbContext.Tenants
               join id in OperacionesVigentes(operadorTenantId, DateTime.UtcNow).Select(o => o.PropietarioTenantId).Distinct()
                   on t.Id equals id
               select new TenantEnCarteraDeGestor(t.Id, t.Nombre))
            .ToListAsync(cancellationToken);

    private IQueryable<AsignacionOperacion> OperacionesVigentes(Guid operadorTenantId, DateTime ahora) =>
        dbContext.AsignacionesOperacion
            .Where(OperacionDelTenantEntero)
            .Where(o => o.Servicio == ServicioCae.Inbound
                        && FuncionAmparoInbound.Ampara(o.Id)
                        && !o.EsRaiz
                        && o.OperadorTenantId == operadorTenantId
                        && o.PropietarioTenantId != operadorTenantId
                        && o.Estado == EstadoAsignacion.Vigente
                        && o.VigenciaDesde <= ahora
                        && (o.VigenciaHasta == null || ahora < o.VigenciaHasta));

    public async Task<int> RetirarAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default)
    {
        var carteras = await (
            from c in dbContext.AsignacionesCartera
            join o in dbContext.AsignacionesOperacion on c.AsignacionOperacionId equals o.Id
            where o.Servicio == ServicioCae.Inbound
                  && !o.EsRaiz
                  && o.OperadorTenantId == operadorTenantId
                  && o.PropietarioTenantId == propietarioTenantId
                  && c.UsuarioId == gestorUsuarioId
                  && c.Estado != EstadoAsignacion.Cerrada
            select c)
            .ToListAsync(cancellationToken);

        var ahora = DateTime.UtcNow;
        foreach (var cartera in carteras)
            cartera.Cerrar(MotivoCierreAsignacion.RetiradaPorElOperador, ahora);
        return carteras.Count;
    }

    public async Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerDelGestorAsync(
        Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default)
    {
        var tenants = await (
            from c in dbContext.AsignacionesCartera
            join o in dbContext.AsignacionesOperacion on c.AsignacionOperacionId equals o.Id
            join t in dbContext.Tenants on o.PropietarioTenantId equals t.Id
            where o.Servicio == ServicioCae.Inbound
                  && !o.EsRaiz
                  && o.OperadorTenantId == operadorTenantId
                  && o.PropietarioTenantId != operadorTenantId
                  && c.UsuarioId == gestorUsuarioId
                  && c.Estado != EstadoAsignacion.Cerrada
            select new TenantEnCarteraDeGestor(o.PropietarioTenantId, t.Nombre))
            .ToListAsync(cancellationToken);

        return tenants
            .GroupBy(t => t.PropietarioTenantId)
            .Select(g => g.First())
            .OrderBy(t => t.Nombre)
            .ToList();
    }

    public Task<bool> TieneOtroResponsableAsync(
        Guid operadorTenantId, Guid propietarioTenantId, Guid excluidoUsuarioId, CancellationToken cancellationToken = default) =>
        (from c in dbContext.AsignacionesCartera
         join o in dbContext.AsignacionesOperacion on c.AsignacionOperacionId equals o.Id
         where o.Servicio == ServicioCae.Inbound
               && !o.EsRaiz
               && o.OperadorTenantId == operadorTenantId
               && o.PropietarioTenantId == propietarioTenantId
               && c.UsuarioId != excluidoUsuarioId
               && c.Rol == RolResponsable
               && c.Estado == EstadoAsignacion.Vigente
               && c.VigenciaHasta == null
         select c.Id)
        .AnyAsync(cancellationToken);

    public async Task<bool> GuardarDetectandoCarreraAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            return false;
        }
        // Solo la carrera esperada: dos altas simultáneas del mismo Gestor CAE bajo la misma operación.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: "23505", ConstraintName: "IX_AsignacionesCartera_UsuarioUniversalVigente"
        })
        {
            dbContext.ChangeTracker.Clear();
            return false;
        }
    }
}
