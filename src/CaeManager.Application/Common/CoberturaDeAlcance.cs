namespace CaeManager.Application.Common;

/// <summary>
/// Cuánto alcanza la persona con la Asignación de Cartera y la operación vigentes, de mayor a menor: sin recorte, el Tenant
/// entero por cartera, o un conjunto de Clientes empresariales. No autoriza nada: repite lo que ya decide
/// <see cref="IAlcanceDatosService"/>.
/// </summary>
/// <param name="Clientes">Vacío si <paramref name="SinRecorte"/> o <paramref name="TenantEntero"/>.</param>
public sealed record CoberturaDeAlcance(bool SinRecorte, bool TenantEntero, IReadOnlyList<Guid> Clientes)
{
    public static readonly CoberturaDeAlcance Ninguna = new(false, false, []);

    public static async Task<CoberturaDeAlcance> LeerAsync(IAlcanceDatosService alcance, CancellationToken cancellationToken)
    {
        if (await alcance.TieneAccesoTotalAsync(cancellationToken)) return new(true, true, []);
        if (await alcance.AlcanzaElTenantEnteroAsync(cancellationToken)) return new(false, true, []);
        return new(false, false, await alcance.ObtenerClienteIdsVisiblesAsync(cancellationToken) ?? []);
    }
}

/// <summary>
/// La cobertura de la propia persona con papel Inbound. El Núcleo no depende de Inbound: la implementa ese módulo, dentro de
/// una petición suya.
/// </summary>
public interface ILectorCoberturaInbound
{
    Task<CoberturaDeAlcance> LeerAsync(CancellationToken cancellationToken);
}
