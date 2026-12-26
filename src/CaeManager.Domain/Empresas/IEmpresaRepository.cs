namespace CaeManager.Domain.Empresas;

public interface IEmpresaRepository
{
    Task<Empresa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Las Empresas no eliminadas del Tenant en curso, releídas de la base las que el contexto ya rastreaba: quien decide
    /// bajo el candado de la regla A-1 (por ejemplo, qué Empresa casa con un CIF) tiene que ver lo que otra operación
    /// confirmó mientras esperaba.
    /// </summary>
    Task<IReadOnlyList<Empresa>> ListarActualizadasAsync(CancellationToken cancellationToken = default);

    /// <summary>Regla de los comandos de alta y edición: Empresa activa con la misma razón social sin distinguir mayúsculas.</summary>
    Task<bool> ExisteConRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default);

    /// <summary>Coincidencias activas según la misma regla de razón social de las altas, en el Tenant propietario actual.</summary>
    Task<IReadOnlyList<Empresa>> ListarActivasPorRazonSocialAsync(string razonSocial, CancellationToken cancellationToken = default);

    /// <summary>Busca también bajas, solo en el Tenant propietario actual, con el CIF normalizado como Empresa.</summary>
    Task<Empresa?> ObtenerDuplicadaPorCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default);

    /// <summary>Lo que compara IX_Empresas_TenantId_RazonSocial: incluye bajas del Tenant propietario actual y compara la razón social recortada, sin cambiar mayúsculas.</summary>
    Task<Empresa?> ObtenerDuplicadaPorRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Las Empresas del Tenant propietario actual, activas y dadas de baja, con la misma razón social recortada sin distinguir
    /// mayúsculas: la regla de <see cref="ExisteConRazonSocialAsync"/> aplicada también a las bajas. Para quien no puede decir
    /// si la coincidencia está activa o de baja (alta mínima de Empresa contratista de Inbound, R2-01): con un solo criterio, una
    /// variante de grafía no distingue una Empresa activa de una dada de baja.
    /// </summary>
    Task<IReadOnlyList<Empresa>> ListarPorRazonSocialIncluyendoBajasAsync(string razonSocial, CancellationToken cancellationToken = default);

    /// <summary>
    /// En una sola lectura, lo que miran <see cref="ObtenerDuplicadaPorCifAsync"/> y
    /// <see cref="ObtenerDuplicadaPorRazonSocialAsync"/>: todas las Empresas del Tenant propietario actual, bajas
    /// incluidas, con el CIF y la razón social tal como están guardados. Para una carga masiva que comprobaría fila a
    /// fila (#1991); como esas dos, no ve lo pendiente de guardar.
    /// </summary>
    Task<IReadOnlyList<IdentidadEmpresa>> ListarIdentidadesIncluyendoBajasAsync(CancellationToken cancellationToken = default);

    Task<bool> ExisteConCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default);

    /// <summary>Una Empresa con Trabajadores no puede eliminarse (ver EliminarEmpresaCommand).</summary>
    Task<bool> TieneTrabajadoresAsync(Guid empresaId, CancellationToken cancellationToken = default);

    /// <summary>
    /// F3b — reemplaza a <c>IClienteRepository.TieneCentrosActivosAsync</c>:
    /// una Empresa actuando como Cliente (titular) con Centros activos no
    /// puede eliminarse (ver EliminarClienteCommand).
    /// </summary>
    Task<bool> TieneCentrosComoTitularAsync(Guid empresaId, CancellationToken cancellationToken = default);

    /// <summary>
    /// F3b-Subcontrata — reemplaza a
    /// <c>ISubcontrataRepository.TieneTrabajadoresAsync</c>. Distinto de
    /// <see cref="TieneTrabajadoresAsync"/>: el FK repuntado conserva la
    /// columna <c>Trabajador.SubcontrataId</c> (no se fusiona con
    /// <c>EmpresaId</c>, mismo patrón P0-1 que el resto de F3b), así que una
    /// Empresa actuando como Subcontrata debe comprobarse por esa columna,
    /// no por <c>EmpresaId</c>.
    /// </summary>
    Task<bool> TieneTrabajadoresComoSubcontrataAsync(Guid empresaId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Si la Empresa tiene algún Vehículo activo, por cualquiera de sus dos vínculos (<c>EmpresaId</c> o
    /// <c>SubcontrataId</c>): con Vehículos no puede darse de baja. Los de la papelera no cuentan; restaurar uno exige que su
    /// Empresa siga activa.
    /// </summary>
    Task<bool> TieneVehiculosAsync(Guid empresaId, CancellationToken cancellationToken = default);

    void Agregar(Empresa empresa);
}
