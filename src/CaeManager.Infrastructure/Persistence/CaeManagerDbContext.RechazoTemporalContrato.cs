using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence;

/// <summary>
/// SQL02 y SQL07 de la auditoría SQL de Inbound: los dos rechazos con los que la base decide con su propio reloj sobre el
/// contrato de acceso, y que antes llegaban al usuario como un 500. <c>GuardarTraduciendoAsync</c> los convierte en
/// <see cref="EscrituraRechazadaPorElRelojDeLaBaseException"/> y <c>RechazoTemporalContratoBehavior</c> los traduce al error de
/// dominio de su comando.
/// </summary>
public partial class CaeManagerDbContext
{
    /// <summary>
    /// Disparador <c>TR_ParticipacionesContratoAcceso_SalidaIrreversible</c> (migración <c>AnadeParticipacionesContratoAcceso</c>),
    /// que lanza sus dos rechazos con este nombre como restricción.
    /// </summary>
    internal const string DisparadorSalidaIrreversibleParticipaciones = "TR_ParticipacionesContratoAcceso_SalidaIrreversible";

    /// <summary>
    /// Texto del <c>RAISE</c> de la participación ya empezada, antes y después de su identificador. Es nuestro, no del servidor:
    /// <c>lc_messages</c> traduce los mensajes de PostgreSQL y el contexto de PL/pgSQL, pero no el texto de un <c>RAISE</c>
    /// (mismo criterio que la #543). El mismo disparador lanza con la misma restricción otro rechazo («ya salió del contrato»),
    /// que no es temporal y sigue siendo un error: lo distingue el texto.
    /// </summary>
    internal const string PrefijoRechazoParticipacionYaEmpezada = "La participación ";

    /// <inheritdoc cref="PrefijoRechazoParticipacionYaEmpezada"/>
    internal const string SufijoRechazoParticipacionYaEmpezada = " ya ha empezado en el contrato de acceso: se retira, no se anula.";

    /// <summary>
    /// Texto del <c>RAISE</c> del cierre fuera de hora de <c>actividad_contrato_cierre_inmutable</c> (migración
    /// <c>RetirarConFechaAjustesYActividadesContrato</c>), antes y después del identificador de la Actividad.
    /// </summary>
    // shortcut: ese RAISE no lleva CONSTRAINT y la función lanza otros tres 23514 sin él, así que solo lo identifica su texto
    // propio. Darle un CONSTRAINT exige redefinir la función en una migración; mientras tanto, RechazoTemporalDeContratoTests
    // ata este texto al de la migración y RetirarConFechaEsquemaBajoRuntimeTests al disparador real.
    internal const string PrefijoRechazoCierreDeActividadFueraDeHora = "El cierre de la Actividad ";

    /// <inheritdoc cref="PrefijoRechazoCierreDeActividadFueraDeHora"/>
    internal const string SufijoRechazoCierreDeActividadFueraDeHora =
        " del contrato lleva la hora en que se escribe (now() ± 5 minutos), no otra.";

    /// <summary>
    /// El rechazo temporal y la fila que nombra, o null si el fallo es otro. Exige el código 23514 y el texto propio del
    /// <c>RAISE</c> con un identificador; para las participaciones, además, el nombre exacto del disparador como restricción.
    /// No mira el contexto de PL/pgSQL, que depende del idioma del servidor. Un 23514 de una restricción CHECK, otro mensaje del
    /// mismo disparador o cualquier otro código no dan rechazo temporal.
    /// </summary>
    internal static (RechazoTemporalDeLaBase Rechazo, Guid FilaId)? RechazoTemporalDeContrato(DbUpdateException ex)
    {
        if (ex.InnerException is not Npgsql.PostgresException
            {
                SqlState: Npgsql.PostgresErrorCodes.CheckViolation, MessageText: { } mensaje
            } rechazo)
            return null;

        if (string.Equals(rechazo.ConstraintName, DisparadorSalidaIrreversibleParticipaciones, StringComparison.Ordinal)
            && IdentificadorEntre(mensaje, PrefijoRechazoParticipacionYaEmpezada, SufijoRechazoParticipacionYaEmpezada) is { } participacion)
            return (RechazoTemporalDeLaBase.ParticipacionYaEmpezada, participacion);

        if (IdentificadorEntre(mensaje, PrefijoRechazoCierreDeActividadFueraDeHora, SufijoRechazoCierreDeActividadFueraDeHora) is { } actividad)
            return (RechazoTemporalDeLaBase.CierreDeActividadFueraDeHora, actividad);

        return null;
    }

    private static Guid? IdentificadorEntre(string mensaje, string prefijo, string sufijo) =>
        mensaje.Length > prefijo.Length + sufijo.Length
        && mensaje.StartsWith(prefijo, StringComparison.Ordinal)
        && mensaje.EndsWith(sufijo, StringComparison.Ordinal)
        && Guid.TryParseExact(mensaje[prefijo.Length..^sufijo.Length], "D", out var id)
            ? id
            : null;

    /// <summary>
    /// Solo campos explícitos, como en la #543: el código, la restricción, el rechazo y la fila. Si se repite lejos de la
    /// medianoche de Madrid, la causa son relojes desviados o una regla del disparador que el dominio dejó de reflejar.
    /// </summary>
    private void AvisarRechazoTemporalDeContrato(Npgsql.PostgresException rechazo, RechazoTemporalDeLaBase motivo, Guid filaId)
    {
        var servicios = ((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)this).Instance;
        if (servicios.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory)) is not Microsoft.Extensions.Logging.ILoggerFactory fabrica)
            return;
        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(
            Microsoft.Extensions.Logging.LoggerFactoryExtensions.CreateLogger<CaeManagerDbContext>(fabrica),
            "La base rechazó con su propio reloj una escritura del contrato de acceso (SQLSTATE {CodigoSql}, restricción {Restriccion}, rechazo {Rechazo}, fila {FilaId}).",
            rechazo.SqlState, rechazo.ConstraintName, motivo, filaId);
    }
}
