namespace CaeManager.Domain.Tenants;

/// <summary>
/// Escritura del CIF del Tenant propietario (<see cref="CifPropietarioTenant"/>). Solo inserta: la base no deja a ningún
/// rol de la aplicación leer, actualizar ni borrar <c>CifsPropietarioTenant</c>, así que la unicidad no se comprueba con
/// una lectura previa, sino con las dos claves únicas de la tabla, y el resultado distingue cuál saltó.
/// </summary>
public interface ICifPropietarioTenantRepository
{
    /// <summary>
    /// Comprueba dentro de la transacción que la única Empresa propia viva del Tenant objetivo tiene este CIF
    /// y mantiene el bloqueo frente a cambios de CIF hasta que termine la transacción.
    /// </summary>
    Task<bool> CoincideConEmpresaPropiaAsync(CifPropietarioTenant declaracion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Añade el CIF declarado y guarda en un mismo guardado todo lo pendiente del acto que lo declara (en
    /// <c>MarcarTenantComoParticipanteTecCommand</c>, la marca de Tenant TEC participante). Si una de las claves únicas lo
    /// rechaza, devuelve cuál y no lanza; quien llama tiene que deshacer el acto entero (lo hace
    /// <c>ITransaccionDeComando</c> al recibir el fallo).
    /// </summary>
    Task<ResultadoDeclaracionCifPropietario> GuardarDeclarandoAsync(CifPropietarioTenant cif, CancellationToken cancellationToken = default);
}

public enum ResultadoDeclaracionCifPropietario
{
    Declarado,

    /// <summary>El CIF ya consta como el de un Tenant propietario: el índice único de <c>Cif</c> (DM-5).</summary>
    CifYaDeclarado,

    /// <summary>
    /// Este Tenant ya tiene un CIF declarado: la clave primaria <c>TenantId</c>. Cambiar el CIF de un Tenant propietario
    /// no tiene regla de producto, así que no se sustituye.
    /// </summary>
    TenantConCifDeclarado,
}
