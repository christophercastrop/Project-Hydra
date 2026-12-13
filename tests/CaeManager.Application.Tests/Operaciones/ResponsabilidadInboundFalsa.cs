using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Domain.Operaciones;

namespace CaeManager.Application.Tests.Operaciones;

/// <summary>
/// <see cref="IResponsabilidadInbound"/> en memoria: Asignaciones de Operación Inbound vigentes por (Operador CAE,
/// Tenant TCE) y carteras Inbound con su estado. Anota el Tenant activo de cada escritura y de cada guardado, para
/// probar que el Command abre el Tenant TCE como ámbito. Que la consulta real filtre servicio, amparo y vigencia bajo
/// RLS no se prueba aquí: es de Infrastructure (hueco declarado en la PR hasta su test de integración).
/// </summary>
public sealed class ResponsabilidadInboundFalsa : IResponsabilidadInbound
{
    public sealed record Cartera(Guid TenantTceId, Guid OperadorTenantId, Guid UsuarioId, string Rol)
    {
        public MotivoCierreAsignacion? Cierre { get; set; }
        public Guid? Actor { get; init; }
    }

    private readonly HashSet<(Guid Operador, Guid TenantTce)> _operaciones = [];
    private readonly Dictionary<Guid, string> _nombres = [];

    public List<Cartera> Carteras { get; } = [];
    public List<Guid?> TenantsAlEscribir { get; } = [];
    public List<Guid?> TenantsAlGuardar { get; } = [];
    public bool PierdeLaCarrera { get; set; }

    public ResponsabilidadInboundFalsa ConOperacion(Guid operador, Guid tenantTce, string nombre = "Organización")
    {
        _operaciones.Add((operador, tenantTce));
        _nombres[tenantTce] = nombre;
        return this;
    }

    public ResponsabilidadInboundFalsa ConCartera(Guid operador, Guid tenantTce, Guid usuario, string rol = "GestorCae")
    {
        Carteras.Add(new Cartera(tenantTce, operador, usuario, rol));
        return this;
    }

    public Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerAsignablesAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TenantEnCarteraDeGestor>>(_operaciones
            .Where(o => o.Operador == operadorTenantId)
            .Select(o => new TenantEnCarteraDeGestor(o.TenantTce, _nombres[o.TenantTce]))
            .ToList());

    public Task<bool> TieneOperacionVigenteAsync(Guid operadorTenantId, Guid propietarioTenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_operaciones.Contains((operadorTenantId, propietarioTenantId)));

    public Task<ResultadoAsignacionResponsabilidadInbound> AsignarAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, Guid actorUsuarioId,
        CancellationToken cancellationToken = default)
    {
        TenantsAlEscribir.Add(AmbitoTenantExplicito.TenantIdActual);
        if (!_operaciones.Contains((operadorTenantId, propietarioTenantId)))
            return Task.FromResult(ResultadoAsignacionResponsabilidadInbound.SinOperacionVigente);
        if (Vivas(operadorTenantId, propietarioTenantId).Any(c => c.UsuarioId == gestorUsuarioId))
            return Task.FromResult(ResultadoAsignacionResponsabilidadInbound.YaAsignada);

        Carteras.Add(new Cartera(propietarioTenantId, operadorTenantId, gestorUsuarioId, "GestorCae") { Actor = actorUsuarioId });
        return Task.FromResult(ResultadoAsignacionResponsabilidadInbound.Asignada);
    }

    public Task<int> RetirarAsync(Guid propietarioTenantId, Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default)
    {
        TenantsAlEscribir.Add(AmbitoTenantExplicito.TenantIdActual);
        var cerradas = Vivas(operadorTenantId, propietarioTenantId).Where(c => c.UsuarioId == gestorUsuarioId).ToList();
        foreach (var cartera in cerradas)
            cartera.Cierre = MotivoCierreAsignacion.RetiradaPorElOperador;
        return Task.FromResult(cerradas.Count);
    }

    public Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerDelGestorAsync(
        Guid operadorTenantId, Guid gestorUsuarioId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TenantEnCarteraDeGestor>>(Carteras
            .Where(c => c.Cierre is null && c.OperadorTenantId == operadorTenantId && c.UsuarioId == gestorUsuarioId)
            .Select(c => c.TenantTceId)
            .Distinct()
            .Select(t => new TenantEnCarteraDeGestor(t, _nombres.GetValueOrDefault(t, "Organización")))
            .ToList());

    public Task<bool> TieneOtroResponsableAsync(
        Guid operadorTenantId, Guid propietarioTenantId, Guid excluidoUsuarioId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Vivas(operadorTenantId, propietarioTenantId).Any(c => c.UsuarioId != excluidoUsuarioId && c.Rol == "GestorCae"));

    public Task<bool> GuardarDetectandoCarreraAsync(CancellationToken cancellationToken = default)
    {
        TenantsAlGuardar.Add(AmbitoTenantExplicito.TenantIdActual);
        return Task.FromResult(!PierdeLaCarrera);
    }

    private IEnumerable<Cartera> Vivas(Guid operador, Guid tenantTce) =>
        Carteras.Where(c => c.Cierre is null && c.OperadorTenantId == operador && c.TenantTceId == tenantTce);
}
