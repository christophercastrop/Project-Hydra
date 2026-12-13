using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Persistence;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class AvisosInboundRepository(CaeManagerDbContext dbContext) : IAvisosInboundRepository
{
    public void Agregar(ReglaAvisoTenantInbound regla) => dbContext.ReglasAvisoInbound.Add(regla);
    public void Agregar(GrupoDestinoAvisoInbound grupo) => dbContext.GruposDestinoAvisoInbound.Add(grupo);
    public void Agregar(AvisoProgramadoInbound aviso) => dbContext.AvisosProgramados.Add(aviso);

    public async Task<ReglaAvisoTenantInbound?> ObtenerReglaAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var regla = (await dbContext.ListarActualesAsync(dbContext.ReglasAvisoInbound, r => r.Id == id && !r.Retirada,
            cancellationToken)).SingleOrDefault();
        if (regla is not null)
            await dbContext.RecargarColeccionAsync(regla, r => r.Centros, cancellationToken);
        return regla;
    }

    public async Task<GrupoDestinoAvisoInbound?> ObtenerGrupoInternoAsync(CancellationToken cancellationToken = default) =>
        (await dbContext.ListarActualesAsync(dbContext.GruposDestinoAvisoInbound,
            g => g.Destino == GrupoDestinoAvisoInbound.GestoresInternos, cancellationToken)).SingleOrDefault();

    public async Task<AvisoProgramadoInbound?> ObtenerAvisoAsync(Guid grupoDestinoId, Guid reglaId, Guid? hechoId,
        DateOnly diaPrevisto, CancellationToken cancellationToken = default) =>
        (await dbContext.ListarActualesAsync(dbContext.AvisosProgramados,
            a => a.GrupoDestinoId == grupoDestinoId && a.ReglaId == reglaId && a.HechoId == hechoId && a.DiaPrevisto == diaPrevisto,
            cancellationToken)).SingleOrDefault();
}
