using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales;

/// <summary>
/// O0-2 (H-3 del plan backend de Inbound): rotación ordinaria o de emergencia de la clave con la que se firman las
/// credenciales de acceso físico (AF-03). La hace desde la aplicación un Actor de Plataforma TALVEG (DECISION_LOG
/// 2026-11-25, «Desde la aplicación», corregido el 2026-12-01) y deja una fila en <c>RegistrosAuditoriaPlataforma</c>.
///
/// <para>
/// <b>Quién.</b> Lo mismo que gestionar subencargados o avisar de un incidente de seguridad
/// (<c>AutorizacionSubencargados.ActorDePlataformaAsync</c>): concesión AdminPlataforma <b>global</b> vigente, desde su
/// propia cuenta y <b>fuera</b> de una Sesión Privilegiada (bajo ella la conexión es <c>cae_app_soporte</c>, sin privilegio
/// sobre la auditoría), con el segundo factor activo y superado en esta sesión hace poco, y un motivo. Una concesión
/// acotada a Tenants no basta: la clave es de toda la plataforma.
/// </para>
///
/// <para>
/// <b>Orden.</b> Dentro de una transacción: primero se guarda la fila de auditoría, y la base vuelve a exigir AdminPlataforma
/// global a nombre de la identidad del contexto RLS firmado; solo si la acepta se rota el llavero, y si la rotación falla
/// la fila se deshace. Así, sin autoridad completa no se rota nada ni se escribe nada. El <c>kid</c> nuevo se fija antes,
/// para que la fila lo nombre y para que un reintento de la transacción no rote dos veces: si el <c>kid</c> ya es el activo,
/// el reintento es un éxito idempotente y escribe la fila; si otra rotación posterior ya lo relevó <b>y el <c>kid</c>
/// relevado sigue en el fichero del llavero</b>, devuelve <see cref="ErroresRotacionClaveFirma.RotacionYaSustituida"/> sin
/// volver a rotar. Límite: si la transacción falla después de rotar, la rotación queda sin su fila (el llavero es un fichero,
/// no entra en la transacción). Lo mismo si el llavero nuevo se publica y no se puede asegurar en disco. En
/// los dos casos se emite un registro crítico con el Actor real, la acción, el <c>kid</c> y un diagnóstico sin texto libre
/// o un código de error. El registro excluye el material de clave.
/// </para>
///
/// <para>
/// Si se pierde la respuesta del COMMIT, se recupera el éxito de la transacción confirmada sin repetir la auditoría.
/// En emergencia se compara la clave observada al confirmar con la activa en disco bajo el cerrojo de escritura.
/// Incluso si otra emergencia borró el kid de un intento anterior, una confirmación obsoleta no vacía el llavero.
/// En la ordinaria, si ya se borró el kid del reintento tras una reversión, puede volver a rotar.
/// </para>
///
/// <para>
/// <b>Efecto.</b> Ordinaria: la clave nueva queda activa y la anterior sigue verificando hasta que caducan los carnés que firmó,
/// que valen hasta un año, y 30 días más para las salidas (<see cref="ConservacionClaveFirmaCredencial"/>): no corta ninguno.
/// Para cortar al momento está la de emergencia: todas las anteriores dejan de verificar y hay que volver a descargar todos los
/// carnés (plan AF-03, § 4).
/// </para>
/// </summary>
/// <param name="Emergencia"><c>true</c> para retirar todas las claves al momento (clave comprometida).</param>
/// <param name="Motivo">Por qué se rota, obligatorio; va a la auditoría de plataforma.</param>
/// <param name="ClaveEsperada">Estado observado antes de confirmar. La emergencia exige que siga vigente.</param>
[AreaDelEncargo("Plataforma")]
public record RotarClaveFirmaCredencialesCommand(bool Emergencia, string Motivo, ClaveCarnesObservada ClaveEsperada) : ICommand;

public class RotarClaveFirmaCredencialesCommandValidator : AbstractValidator<RotarClaveFirmaCredencialesCommand>
{
    public RotarClaveFirmaCredencialesCommandValidator()
    {
        RuleFor(c => c.Motivo)
            .Must(m => !string.IsNullOrWhiteSpace(m))
            .WithMessage("Indica el motivo de la rotación.")
            .MaximumLength(RegistroAuditoriaPlataforma.LongitudMaximaMotivo)
            .WithMessage($"El motivo no puede superar {RegistroAuditoriaPlataforma.LongitudMaximaMotivo} caracteres.");
    }
}

public static class ErroresRotacionClaveFirma
{
    public static readonly Error SinUsuario = Error.Crear(
        "RotacionClaveFirma.SinUsuario", "No pudimos identificarte. Vuelve a iniciar sesión.");

    public static readonly Error SoloActorDePlataforma = Error.Crear(
        "RotacionClaveFirma.SoloActorDePlataforma",
        "Solo un Actor de Plataforma TALVEG con administración de plataforma global, desde su propia cuenta, rota la clave de firma de las credenciales.");

    public static readonly Error SinDobleFactor = Error.Crear(
        "RotacionClaveFirma.SinDobleFactor", "Activa la verificación en dos pasos para rotar la clave de firma de las credenciales.");

    public static readonly Error TotpNoVerificado = Error.Crear(
        "RotacionClaveFirma.TotpNoVerificado", "Vuelve a verificar tu segundo factor para rotar la clave de firma de las credenciales.");

    public static readonly Error MotivoObligatorio = Error.Crear(
        "RotacionClaveFirma.MotivoObligatorio", "Indica el motivo de la rotación.");

    public static readonly Error LlaveroIlegible = Error.Crear(
        "RotacionClaveFirma.LlaveroIlegible",
        "No se puede leer el llavero de claves de firma, así que no se ha rotado. Si la clave está comprometida, usa la rotación de emergencia.");

    public static readonly Error ClaveCambiada = Error.Crear(
        "RotacionClaveFirma.ClaveCambiada",
        "El llavero ha cambiado. Revisa la clave activa y la auditoría antes de iniciar otra emergencia.");

    public static readonly Error RotacionYaSustituida = Error.Crear(
        "RotacionClaveFirma.RotacionYaSustituida",
        "Esta rotación ya se hizo, pero otra rotación posterior la ha sustituido, así que no se repite. Revisa en la auditoría de plataforma cuál es la clave activa.");
}

public static class AutorizacionRotacionCarnes
{
    public static async Task<Result<Guid>> ComprobarAsync(
        ICurrentUserService usuarioActual, ISesionPrivilegiadaActual sesionPrivilegiada,
        IAutorizacionAdminPlataforma autorizacion, CancellationToken cancellationToken)
    {
        // Mismo orden y mismas barreras que AutorizacionSubencargados.ActorDePlataformaAsync.
        if (await sesionPrivilegiada.ObtenerAsync(cancellationToken) is not null)
            return Result.Fallo<Guid>(ErroresRotacionClaveFirma.SoloActorDePlataforma);
        if (await usuarioActual.ObtenerUsuarioActualIdAsync() is not { } actorId)
            return Result.Fallo<Guid>(ErroresRotacionClaveFirma.SinUsuario);
        if (!await autorizacion.PuedeGlobalmenteAsync(actorId, cancellationToken))
            return Result.Fallo<Guid>(ErroresRotacionClaveFirma.SoloActorDePlataforma);
        if (!await usuarioActual.TieneDobleFactorActivoAsync())
            return Result.Fallo<Guid>(ErroresRotacionClaveFirma.SinDobleFactor);
        if (!await usuarioActual.SuperoTotpEnSesionAsync())
            return Result.Fallo<Guid>(ErroresRotacionClaveFirma.TotpNoVerificado);

        return Result.Exito(actorId);
    }
}

public class RotarClaveFirmaCredencialesCommandHandler(
    ICurrentUserService usuarioActual,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IAutorizacionAdminPlataforma autorizacion,
    IAdministradorLlaveroCredencialAcceso llavero,
    IFirmanteCredencialAcceso firmante,
    IPlataformaWriter writer,
    IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion,
    TimeProvider reloj,
    ILogger<RotarClaveFirmaCredencialesCommandHandler> logger)
    : IRequestHandler<RotarClaveFirmaCredencialesCommand, Result>
{
    private const string TextoRotacionSinAuditoria =
        "La clave de firma de credenciales se rotó (actor {ActorId}, acción {Accion}, kid {Kid}) y la transacción no " +
        "guardó su fila de auditoría de plataforma. Registra la rotación a mano en la auditoría. ";

    // Con una excepción no se sabe si el COMMIT llegó a confirmarse: la recuperación de la transacción puede agotar los
    // reintentos con la confirmación aún en curso, o no poder determinar su estado. Registrarla a mano sin mirar antes
    // podría duplicar la fila que la transacción sí guardó.
    private const string TextoRotacionConAuditoriaIncierta =
        "La clave de firma de credenciales se rotó (actor {ActorId}, acción {Accion}, kid {Kid}) y la transacción terminó " +
        "con una excepción, así que no se sabe si guardó su fila de auditoría de plataforma. Comprueba en " +
        "RegistrosAuditoriaPlataforma si existe la fila de ese kid antes de registrar la rotación a mano. ";

    private const string TextoRotacionSinAsegurar =
        "La clave de firma de credenciales se rotó (actor {ActorId}, acción {Accion}, kid {Kid}) y ya está en uso, pero no se " +
        "pudo asegurar en disco: una caída del servidor podría devolver el llavero anterior. Revisa el disco y, cuando esté bien, repite la rotación. La transacción " +
        "se deshizo: registra también esta en la auditoría. ";

    public async Task<Result> Handle(RotarClaveFirmaCredencialesCommand request, CancellationToken cancellationToken)
    {
        // El validador ya lo exige en el pipeline; se repite porque el handler no debe depender de él para no rotar.
        if (string.IsNullOrWhiteSpace(request.Motivo) || request.Motivo.Trim().Length > RegistroAuditoriaPlataforma.LongitudMaximaMotivo)
            return Result.Fallo(ErroresRotacionClaveFirma.MotivoObligatorio);

        var actor = await AutorizacionRotacionCarnes.ComprobarAsync(
            usuarioActual, sesionPrivilegiada, autorizacion, cancellationToken);
        if (actor.EsFallido)
            return Result.Fallo(actor.Error);
        var actorId = actor.Valor;

        var accion = request.Emergencia
            ? AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales
            : AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales;
        var kidNuevo = llavero.NuevoKid();
        var detalle = Detalle(kidNuevo, request.Emergencia);

        // Si un intento ya rotó el llavero (un fichero, fuera de la transacción) y la transacción acaba fallando, la
        // rotación queda sin su fila: se deja rastro crítico antes de propagar.
        var rotado = false;
        Result resultado;
        try
        {
            resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
            {
                writer.AnadirRegistroAuditoria(RegistroAuditoriaPlataforma.Registrar(
                    actorId, accion, request.Motivo, segundoFactorVerificado: true, reloj.GetUtcNow().UtcDateTime,
                    detalle: detalle));

                // La base repite la autorización (RLS de RegistrosAuditoriaPlataforma). Si la niega, lanza y no se rota.
                await unitOfWork.SaveChangesAsync(ct);

                try
                {
                    // Con kidNuevo ya activo (lo rotó un intento anterior de esta transacción) el llavero no cambia nada:
                    // éxito idempotente, y la fila de este intento es la que queda.
                    if (request.Emergencia)
                        llavero.RotarDeEmergencia(kidNuevo, request.ClaveEsperada);
                    else
                        llavero.Rotar(kidNuevo);
                    rotado = true;
                }
                catch (ClaveCarnesCambiadaException)
                {
                    // Deshacer la fila de este intento. Otro envío ya cambió la clave que se confirmó.
                    return Result.Fallo(ErroresRotacionClaveFirma.ClaveCambiada);
                }
                catch (RotacionDeClaveSustituidaException)
                {
                    // Un intento anterior sí publicó el kid, que sigue en disco pero ya fue relevado.
                    rotado = true;
                    return Result.Fallo(ErroresRotacionClaveFirma.RotacionYaSustituida);
                }
                catch (LlaveroSinAsegurarException)
                {
                    // Ya rotó, aunque no esté asegurada en disco: la fila se deshace con la excepción y queda el registro crítico.
                    rotado = true;
                    throw;
                }
                catch (InvalidOperationException)
                {
                    return Result.Fallo(ErroresRotacionClaveFirma.LlaveroIlegible); // deshace la fila de auditoría
                }

                return Result.Exito();
            }, cancellationToken);
        }
        catch (Exception ex) when (rotado)
        {
            logger.LogCritical((ex is LlaveroSinAsegurarException ? TextoRotacionSinAsegurar : TextoRotacionConAuditoriaIncierta) + "{Diagnostico}",
                actorId, accion, kidNuevo, DiagnosticoExcepcion.Describir(ex));
            throw;
        }

        if (resultado.EsFallido && rotado)
            logger.LogCritical(TextoRotacionSinAuditoria + "{CodigoError}",
                actorId, accion, kidNuevo, resultado.Error.Codigo);
        return resultado;
    }

    /// <summary>
    /// Solo identificadores técnicos (kid), nunca material de clave. Las claves de antes se leen antes de rotar; con el
    /// llavero ilegible se dice así y la emergencia sigue.
    /// </summary>
    private string Detalle(string kidNuevo, bool emergencia)
    {
        string antes;
        try
        {
            var claves = firmante.ClavesPublicasVigentes();
            antes = claves.Count == 0
                ? "ninguna"
                : string.Join(", ", claves.Select(c => c.Activa ? $"{c.Kid} (activa)" : c.Kid));
        }
        catch (InvalidOperationException)
        {
            antes = "llavero ilegible";
        }

        var detalle = emergencia
            ? $"kid nuevo {kidNuevo}; retiradas al momento: {antes}"
            : $"kid nuevo {kidNuevo}; verificaban antes: {antes}";
        return detalle.Length <= RegistroAuditoriaPlataforma.LongitudMaximaDetalle
            ? detalle
            : detalle[..(RegistroAuditoriaPlataforma.LongitudMaximaDetalle - 1)] + "…";
    }
}
