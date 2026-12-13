namespace CaeManager.Domain.Inbound.Configuracion;

public interface IAvisosInboundRepository
{
    void Agregar(ReglaAvisoTenantInbound regla);
    void Agregar(GrupoDestinoAvisoInbound grupo);
    void Agregar(AvisoProgramadoInbound aviso);

    Task<ReglaAvisoTenantInbound?> ObtenerReglaAsync(Guid id, CancellationToken cancellationToken = default);
    Task<GrupoDestinoAvisoInbound?> ObtenerGrupoInternoAsync(CancellationToken cancellationToken = default);
    Task<AvisoProgramadoInbound?> ObtenerAvisoAsync(Guid grupoDestinoId, Guid reglaId, Guid? hechoId,
        DateOnly diaPrevisto, CancellationToken cancellationToken = default);
    Task<AvisoProgramadoInbound?> ObtenerAvisoAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Guid>> ListarPendientesAsync(DateOnly hoy, DateTime ahoraUtc, int limite,
        CancellationToken cancellationToken = default);
    Task<GrupoDestinoAvisoInbound> ObtenerOCrearGrupoInternoAsync(CancellationToken cancellationToken = default);
    Task<AvisoProgramadoInbound> ObtenerOCrearAvisoAsync(AvisoProgramadoInbound aviso,
        CancellationToken cancellationToken = default);
}
