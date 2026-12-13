namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;

/// <summary>
/// El vínculo del contrato de acceso con el Tenant TEC por el CIF de su Empresa contratista (DN-1 (b), decisión de Chris del
/// 2026-12-05), por la función <c>app_inbound_vincular_contrato_por_cif</c> de la migración
/// <c>AnadeVinculoContratoPorCifInbound</c>. La función toma el Tenant TCE y el Usuario del contexto firmado, el CIF del propio
/// contrato, exige la línea Inbound, cuenta los límites del cotejo de CIF, deja su traza y escribe el vínculo: el
/// identificador del Tenant TEC no sale de la base. La implementación rechaza transacciones del llamante.
/// <para>
/// El único consumidor, <see cref="VincularTenantContratistaCommandHandler"/>, comprueba la capacidad y la visibilidad
/// del contrato antes de llamar y revalida esta última con el bloqueo tomado, antes de confirmar la transacción propia.
/// Solo para <see cref="ResultadoVinculoPorCif.Vinculado"/> se escribe la fila «Modificado» del contrato. El vínculo,
/// las trazas del cotejo y esa fila se confirman o se deshacen juntos. Un cotejo sin coincidencia también consume límite.
/// </para>
/// </summary>
public interface IVinculoContratoPorCif
{
    /// <param name="version">La Version del contrato que el Gestor CAE tenía delante: otra da <see cref="ResultadoVinculoPorCif.ConflictoVersion"/>.</param>
    /// <param name="cifConfirmado">CIF normalizado mostrado al confirmar. Se compara bajo bloqueo antes del cotejo.</param>
    Task<ResultadoVinculoPorCif> VincularAsync(Guid contratoAccesoId, Guid version, string cifConfirmado,
        Func<CancellationToken, Task<bool>> revalidarCartera, CancellationToken cancellationToken = default);
}

/// <summary>Resultado del vínculo. Nunca devuelve el identificador del Tenant TEC.</summary>
public enum ResultadoVinculoPorCif
{
    /// <summary>El contrato ha quedado vinculado con el Tenant TEC del CIF de su Empresa contratista.</summary>
    Vinculado,

    /// <summary>
    /// Sin coincidencia en la función o sin contrato y Empresa contratista visibles bajo RLS.
    /// No revela si otro Tenant tiene el CIF.
    /// </summary>
    SinCoincidencia,

    /// <summary>El contrato ya estaba vinculado: el vínculo se escribe una sola vez.</summary>
    YaVinculado,

    /// <summary>El CIF de la Empresa contratista cambió. No se llamó a la función ni se consumió límite.</summary>
    CifModificado,

    /// <summary>El contrato cambió desde que el Gestor CAE lo leyó (otra Version).</summary>
    ConflictoVersion,

    /// <summary>Uno de los dos límites del cotejo de CIF (54000), compartidos con el vínculo: no dice si había coincidencia.</summary>
    LimiteSuperado,

    /// <summary>La función lo negó (42501): sin contexto firmado o sin la línea Inbound vigente.</summary>
    Denegado,

    /// <summary>El contrato dejó de ser visible durante la espera. Se deshizo la operación.</summary>
    FueraDeCartera,
}
