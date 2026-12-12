namespace CaeManager.Domain.Inbound.PerfilesTrabajador;

/// <summary>Qué disparador de <c>PerfilesTrabajador</c> rechazó el guardado.</summary>
public enum MotivoRechazoPerfilTrabajador
{
    /// <summary><c>TR_PerfilesTrabajador_VersionEmpezadaNoCambia</c>: la versión que se sustituía ya ha empezado para la base.</summary>
    VersionEmpezada,

    /// <summary><c>TR_PerfilesTrabajador_TrabajadorNoAnonimizado</c>: el Trabajador se anonimizó antes del guardado.</summary>
    TrabajadorAnonimizado,
}

/// <summary>
/// La base rechazó el guardado de una versión del perfil del Trabajador con uno de sus disparadores, que se reconocen por
/// el nombre de restricción que declaran (<c>RAISE … USING CONSTRAINT</c>). Solo la lanza la persistencia, y solo para esos
/// dos: cualquier otro 23514 (el CHECK del convenio) sigue siendo un error.
/// </summary>
public sealed class PerfilTrabajadorRechazadoPorLaBaseException(MotivoRechazoPerfilTrabajador motivo, Exception innerException)
    : Exception("La base rechazó la versión del perfil del Trabajador.", innerException)
{
    public MotivoRechazoPerfilTrabajador Motivo { get; } = motivo;
}
