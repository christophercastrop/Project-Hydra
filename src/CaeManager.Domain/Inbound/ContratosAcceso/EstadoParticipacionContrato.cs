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
    Retirada
}
