using CaeManager.Application.Operaciones;

namespace CaeManager.IntegrationTests;

/// <summary>
/// <see cref="IResponsabilidadInbound"/> sin ninguna Asignación de Cartera Inbound, para los arneses de desactivación que
/// no prueban la responsabilidad Inbound (la prueban <c>DesactivarGestorCaeCierraResponsabilidadInboundTests</c> en
/// Application). No escribe nada.
/// </summary>
internal sealed class ResponsabilidadInboundSinCarteras : IResponsabilidadInbound
{
    public static readonly ResponsabilidadInboundSinCarteras Instancia = new();

    public Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerAsignablesAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TenantEnCarteraDeGestor>>([]);

    public Task<bool> TieneOperacionVigenteAsync(Guid operadorTenantId, Guid propietarioTenantId, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<ResultadoAsignacionResponsabilidadInbound> AsignarAsync(Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, Guid actorUsuarioId, CancellationToken cancellationToken = default) =>
        Task.FromResult(ResultadoAsignacionResponsabilidadInbound.SinOperacionVigente);

    public Task<int> RetirarAsync(Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default) => Task.FromResult(0);

    public Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerDelGestorAsync(Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TenantEnCarteraDeGestor>>([]);

    public Task<bool> TieneOtroResponsableAsync(Guid operadorTenantId, Guid propietarioTenantId, Guid excluidoUsuarioId, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<bool> GuardarDetectandoCarreraAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
}