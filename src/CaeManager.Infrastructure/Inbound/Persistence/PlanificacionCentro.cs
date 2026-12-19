using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class PlanificacionCentro(CaeManagerDbContext db) : IPlanificacionCentro, ILectorPlanificacionCentro
{
    public void Agregar(ReglaDocumentalPermisoCentro regla) => db.Add(regla);

    public Task<List<ReglaDocumentalPermisoCentro>> ReglasActualesAsync(Guid centro, Guid[] actividades, CancellationToken ct)
    {
        var reglas = db.Set<ReglaDocumentalPermisoCentro>().AsNoTracking()
            .Where(r => r.CentroId == centro && actividades.Contains(r.ActividadId));
        return reglas.Where(r => !reglas.Any(n => n.TenantId == r.TenantId && n.ActividadId == r.ActividadId
            && n.Tipo == r.Tipo && n.Revision > r.Revision)).ToListAsync(ct);
    }

    public Task<List<SolicitudConTrabajo>> SolicitudesAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct) =>
        (from s in db.Set<SolicitudPermisoTrabajoCentro>().AsNoTracking()
         join t in db.Set<TrabajoProgramadoCentro>().AsNoTracking()
             on new { s.TenantId, s.CentroId, s.TrabajoId } equals new { t.TenantId, t.CentroId, TrabajoId = t.Id }
         where s.CentroId == centro && s.HastaUtc > desde && s.DesdeUtc < hasta
         orderby s.DesdeUtc, s.Id
         select new SolicitudConTrabajo(s, t)).ToListAsync(ct);

    public Task<List<ZonaTrabajoCentro>> ZonasAsync(Guid centro, Guid[] utilizadas, CancellationToken ct) =>
        db.Set<ZonaTrabajoCentro>().AsNoTracking()
            .Where(z => z.CentroId == centro && (z.RetiradaEnUtc == null || utilizadas.Contains(z.Id)))
            .OrderBy(z => z.Nombre).ThenBy(z => z.Id).ToListAsync(ct);

    public Task<bool> CubreFranjaAsync(Guid centro, Guid trabajo, Guid version, DateTime desde, DateTime hasta, CancellationToken ct) =>
        db.Set<TrabajoProgramadoCentro>().AnyAsync(t => t.CentroId == centro && t.Id == trabajo && t.Version == version
            && t.CanceladoEnUtc == null && t.DesdeUtc <= desde && t.HastaUtc >= hasta, ct);

    public Task<List<TrabajoProgramadoCentro>> TrabajosAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct) =>
        db.Set<TrabajoProgramadoCentro>().AsNoTracking().Where(t => t.CentroId == centro && t.CanceladoEnUtc == null
            && t.HastaUtc > desde && t.DesdeUtc < hasta).OrderBy(t => t.DesdeUtc).ThenBy(t => t.Id).ToListAsync(ct);

    public Task<List<MedidaConcurrenciaCentro>> MedidasAsync(Guid centro, Guid matriz, Guid[] versiones, CancellationToken ct) =>
        db.Set<MedidaConcurrenciaCentro>().AsNoTracking().Where(m => m.CentroId == centro && m.MatrizId == matriz
            && versiones.Contains(m.PrimeraVersion) && versiones.Contains(m.SegundaVersion)).ToListAsync(ct);

    public Task<ZonaTrabajoCentro?> ZonaAsync(Guid centro, Guid id, CancellationToken ct) =>
        ParaEditarAsync(db.Set<ZonaTrabajoCentro>().Where(z => z.CentroId == centro && z.Id == id), ct);

    public Task<TrabajoProgramadoCentro?> TrabajoAsync(Guid centro, Guid id, CancellationToken ct) =>
        ParaEditarAsync(db.Set<TrabajoProgramadoCentro>().Where(t => t.CentroId == centro && t.Id == id), ct);

    private async Task<T?> ParaEditarAsync<T>(IQueryable<T> consulta, CancellationToken ct) where T : class
    {
        var entidad = await consulta.AsTracking().SingleOrDefaultAsync(ct);
        if (entidad is null)
            return null;
        var entrada = db.Entry(entidad);
        if (entrada.State != EntityState.Unchanged)
            return null;
        await entrada.ReloadAsync(ct);
        return entrada.State == EntityState.Unchanged ? entidad : null;
    }

    public Task<ContratoAcceso?> ContratoAsync(Guid centro, Guid clienteEmpresarial, Guid id, CancellationToken ct) =>
        db.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
            .SingleOrDefaultAsync(c => c.CentroId == centro && c.ClienteEmpresarialId == clienteEmpresarial && c.Id == id, ct);

    public Task<ActividadContrato?> ActividadAsync(Guid contrato, Guid id, CancellationToken ct) =>
        db.Set<ActividadContrato>().AsNoTracking().SingleOrDefaultAsync(a => a.ContratoAccesoId == contrato && a.Id == id, ct);

    public Task<SolicitudPermisoTrabajoCentro?> SolicitudAsync(Guid centro, Guid id, CancellationToken ct) =>
        ParaEditarAsync(db.Set<SolicitudPermisoTrabajoCentro>().Where(s => s.CentroId == centro && s.Id == id), ct);

    public void Agregar(SolicitudPermisoTrabajoCentro solicitud) => db.Add(solicitud);

    public void Agregar(ZonaTrabajoCentro zona) => db.Add(zona);
    public void Agregar(TrabajoProgramadoCentro trabajo) => db.Add(trabajo);
    public void Agregar(MedidaConcurrenciaCentro medida) => db.Add(medida);

    public async Task<bool> GuardarAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException) { return false; }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        { SqlState: "23505", ConstraintName: "UX_SolicitudPermisoTrabajo_Activa" or "UX_ReglaDocumentalPermisoCentro_Revision" }
            or PostgresException
        {
            SqlState: "23514",
            ConstraintName: "CK_ReglaDocumentalPermisoCentro_Vigencia" or "CK_ReglaDocumentalPermisoCentro_Datos"
                    or "CK_SolicitudPermisoTrabajo_Vigencia" or "CK_SolicitudPermisoTrabajo_Retirada"
                    or "CK_SolicitudPermisoTrabajo_Asignacion" or "CK_SolicitudPermisoTrabajo_Datos"
        })
        {
            return false;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        { SqlState: "23505", ConstraintName: "UX_ZonasTrabajoCentro_Nombre" or "UX_TrabajoProgramadoCentro_Franja" or "UX_MedidaConcurrenciaCentro_Cruce" }
            or PostgresException { SqlState: "23514", ConstraintName: "CK_ZonaTrabajoCentro_Vigencia" or "CK_TrabajoProgramadoCentro_Vigencia" or "CK_MedidaConcurrenciaCentro_Vigencia" })
        {
            return false;
        }
    }
}
