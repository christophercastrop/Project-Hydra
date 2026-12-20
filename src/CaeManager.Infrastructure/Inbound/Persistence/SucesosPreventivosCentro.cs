using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class SucesosPreventivosCentro(CaeManagerDbContext db, IBandejaSalidaEventos salidaTransaccional)
    : ISucesosPreventivosCentro, ILectorSucesosCentro, IPropuestasAvisoSuceso
{
    private Task<Guid?> CambioVigenteAsync(CancellationToken ct)
    {
        var codigo = CambioConfiguracionInbound.CodigoDe(CadenaInbound.AccidenteOParalizacion);
        return (from c in db.ConfiguracionesInboundTenant
                join h in db.CambiosConfiguracionInbound on c.Id equals h.ConfiguracionInboundTenantId
                where h.Ajuste == codigo && (c.ModoAccidenteOParalizacion == ModoCadena.SoloProponer
                    || c.ModoAccidenteOParalizacion == ModoCadena.Activa)
                orderby h.VersionNueva descending
                select (Guid?)h.Id).FirstOrDefaultAsync(ct);
    }

    public async Task ProponerAvisoAsync(SucesoPreventivoCentro suceso, MotivoAvisoSuceso motivo, CancellationToken ct)
    {
        if (PropuestaAvisoSuceso.Corresponde(suceso, motivo) && await CambioVigenteAsync(ct) is { } cambio)
            salidaTransaccional.Registrar(new AvisoSucesoSolicitado(suceso.Id, cambio, motivo));
    }

    public async Task PrepararAsync(Guid eventoId, AvisoSucesoSolicitado hecho, DateTime ahoraUtc, CancellationToken ct)
    {
        if (await CambioVigenteAsync(ct) != hecho.CambioConfiguracionId)
            return;
        var suceso = await db.Set<SucesoPreventivoCentro>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == hecho.SucesoId, ct);
        if (suceso is null || !PropuestaAvisoSuceso.Corresponde(suceso, hecho.Motivo)
            || await db.Set<PropuestaAvisoSuceso>().AnyAsync(p => p.SucesoId == hecho.SucesoId && p.Motivo == hecho.Motivo, ct))
            return;
        db.Add(PropuestaAvisoSuceso.Preparar(suceso, hecho.Motivo, eventoId, hecho.CambioConfiguracionId, ahoraUtc));
    }

    public async Task<List<PropuestaAvisoSucesoDto>> PropuestasVigentesAsync(Guid[] abiertos, CancellationToken ct)
    {
        if (abiertos.Length == 0 || await CambioVigenteAsync(ct) is not { } cambio)
            return [];
        return await (from p in db.Set<PropuestaAvisoSuceso>().AsNoTracking()
                      join s in db.Set<SucesoPreventivoCentro>().AsNoTracking() on p.SucesoId equals s.Id
                      where abiertos.Contains(p.SucesoId) && p.CambioConfiguracionId == cambio && s.CerradoEnUtc == null
                      orderby p.PreparadaEnUtc, p.Id
                      select new PropuestaAvisoSucesoDto(p.SucesoId, p.Motivo, p.PreparadaEnUtc,
                          p.Motivo == MotivoAvisoSuceso.Accidente || s.Tipo == TipoSucesoPreventivo.Paralizacion
                              ? s.OcurridoEnUtc : s.ParalizadaEnUtc!.Value,
                          p.Motivo == MotivoAvisoSuceso.Accidente ? s.EmpresasPresentesCentro : s.EmpresasAlParalizar!))
            .ToListAsync(ct);
    }

    public Task<List<Guid>> ParalizadasAsync(Guid centro, CancellationToken ct) =>
        db.Set<SucesoPreventivoCentro>().Where(s => s.CentroId == centro
            && s.ParalizadaEnUtc != null && s.CerradoEnUtc == null).Select(s => s.ZonaId).Distinct().ToListAsync(ct);

    public Task<bool> ParalizadaAsync(Guid centro, Guid zona, CancellationToken ct) =>
        db.Set<SucesoPreventivoCentro>().AnyAsync(s => s.CentroId == centro && s.ZonaId == zona
            && s.ParalizadaEnUtc != null && s.CerradoEnUtc == null, ct);

    public Task<List<SucesoPreventivoCentro>> AbiertosODelDiaAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct) =>
        db.Set<SucesoPreventivoCentro>().AsNoTracking().Include(s => s.Medidas)
            .Where(s => s.CentroId == centro && (s.CerradoEnUtc == null || s.OcurridoEnUtc >= desde && s.OcurridoEnUtc < hasta))
            .OrderByDescending(s => s.OcurridoEnUtc).ThenByDescending(s => s.Id).ToListAsync(ct);

    public async Task<SucesoPreventivoCentro?> ParaEditarAsync(Guid centro, Guid id, CancellationToken ct)
    {
        var suceso = await db.Set<SucesoPreventivoCentro>().AsNoTracking().Include(s => s.Medidas)
            .SingleOrDefaultAsync(s => s.CentroId == centro && s.Id == id, ct);
        if (suceso is null)
            return null;

        var anterior = db.ChangeTracker.Entries<SucesoPreventivoCentro>().SingleOrDefault(e => e.Entity.Id == id);
        var medidas = db.ChangeTracker.Entries<MedidaCorrectoraCentro>().Where(e => e.Entity.SucesoId == id).ToList();
        if (anterior is { State: not EntityState.Unchanged } || medidas.Any(e => e.State != EntityState.Unchanged))
            return null;
        foreach (var entrada in medidas)
            entrada.State = EntityState.Detached;
        if (anterior is not null)
            anterior.State = EntityState.Detached;
        db.Attach(suceso);
        return suceso;
    }

    public void Agregar(SucesoPreventivoCentro suceso) => db.Add(suceso);
    public void Agregar(MedidaCorrectoraCentro medida) => db.Add(medida);

    public async Task<bool> GuardarAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException) { return false; }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        {
            SqlState: "23514",
            ConstraintName: "CK_SucesoPreventivoCentro_Vigencia" or "CK_SucesoPreventivoCentro_Presencias"
                or "CK_MedidaCorrectoraCentro_Vigencia"
        })
        {
            return false;
        }
    }
}
