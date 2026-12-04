namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// El ciclo de vida de una <see cref="ParticipacionContratoAcceso"/> dentro de su contrato (IN-44). Se guarda como texto.
/// No es el estado de cumplimiento de la Empresa contratista, que se calcula al leer, por participación.
/// </summary>
public enum EstadoParticipacionContrato
{
    /// <summary>La Empresa contratista está dentro del contrato.</summary>
    Activa,

    /// <summary>La Empresa contratista salió del contrato en su fecha de retirada. Es un estado final, que conserva su historial.</summary>
    Retirada,

    /// <summary>
    /// La Empresa contratista salió antes de su fecha de alta (DECISION_LOG 2026-11-25, «Se anula»): no cuenta ningún día
    /// dentro del contrato y no impide que vuelva a darse de alta. Es un estado final.
    /// </summary>
    Anulada
}
