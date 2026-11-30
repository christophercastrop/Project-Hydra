namespace CaeManager.Infrastructure.Autenticacion;

/// <summary>
/// La política vigente de la extensión de un Tenant propietario: su generación
/// (<c>ParametroSistema.GeneracionPoliticaExtension</c>, decisión del 2026-11-16, #2294) y el plazo de inactividad de la
/// misma fila. La credencial de la extensión lleva la generación vigente al emitirse y solo vale mientras coincida con
/// esta; el plazo se lee junto a ella para que la credencial no salga con un plazo más largo que el que rige en la base
/// en ese momento (el del principal de un circuito puede ser anterior a un acortamiento).
///
/// <para>
/// Quien llama pasa siempre el Tenant propietario de la cuenta de la credencial, nunca el de la petición, el de un
/// Tenant visitado ni el de una Sesión Privilegiada: la política es del Tenant propietario de los datos de la cuenta.
/// </para>
/// </summary>
public interface IGeneracionPoliticaExtension
{
    /// <summary>
    /// La política vigente, o <c>null</c> si no se ha podido leer: error de lectura, ninguna fila de ajustes visible o
    /// más de una. Con <c>null</c> no se emite ni se admite ninguna credencial: fallo cerrado. Que no haya fila no vale
    /// por la generación 0, porque una fila invisible por RLS se confundiría con una inexistente y revivirían los tokens
    /// de antes de la primera subida.
    /// </summary>
    Task<PoliticaExtensionVigente?> LeerAsync(Guid tenantPropietarioId, CancellationToken cancellationToken = default);
}

/// <summary>Generación y plazo de inactividad vigentes de un Tenant propietario, leídos de la misma fila.</summary>
public sealed record PoliticaExtensionVigente(int Generacion, int MinutosInactividadSesion);
