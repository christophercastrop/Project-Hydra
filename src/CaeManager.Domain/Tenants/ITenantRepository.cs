namespace CaeManager.Domain.Tenants;

public interface ITenantRepository
{
    Task<bool> ExisteConNombreAsync(string nombre, CancellationToken cancellationToken = default);

    /// <summary>El Tenant rastreado, para mutarlo y guardarlo con la unidad de trabajo.</summary>
    Task<Tenant?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pregunta a la base, no al contexto, si el logo guardado del Tenant es el archivo de esta clave. Si la conexión no ve
    /// el Tenant no se puede comprobar y responde que sí: quien decide con esto si borra un archivo no lo borra.
    /// </summary>
    Task<bool> PodriaUsarLogoAsync(Guid id, string clave, CancellationToken cancellationToken = default);

    void Agregar(Tenant tenant);
}
