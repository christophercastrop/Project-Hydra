using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using FluentValidation;
using MediatR;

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
/// para que la fila lo nombre y para que un reintento de la transacción no rote dos veces. Límite: si la confirmación de
/// la transacción falla después de rotar, la rotación queda sin su fila (el llavero es un fichero, no entra en la transacción).
/// </para>
///
/// <para>
/// <b>Efecto.</b> Ordinaria: la clave nueva queda activa y la anterior verifica 30 días después de la última fecha máxima
/// que firmó (<see cref="ConservacionClaveFirmaCredencial"/>). Emergencia: todas las anteriores dejan de verificar al
/// momento y hay que volver a descargar todos los carnés (plan AF-03, § 4).
/// </para>
/// </summary>
/// <param name="Emergencia"><c>true</c> para retirar todas las claves al momento (clave comprometida).</param>
/// <param name="Motivo">Por qué se rota, obligatorio; va a la auditoría de plataforma.</param>
[AreaDelEncargo("Plataforma")]
public record RotarClaveFirmaCredencialesCommand(bool Emergencia, string Motivo) : ICommand;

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
    TimeProvider reloj)
    : IRequestHandler<RotarClaveFirmaCredencialesCommand, Result>
{
    public async Task<Result> Handle(RotarClaveFirmaCredencialesCommand request, CancellationToken cancellationToken)
    {
        // El validador ya lo exige en el pipeline; se repite porque el handler no debe depender de él para no rotar.
        if (string.IsNullOrWhiteSpace(request.Motivo) || request.Motivo.Trim().Length > RegistroAuditoriaPlataforma.LongitudMaximaMotivo)
            return Result.Fallo(ErroresRotacionClaveFirma.MotivoObligatorio);

        // Mismo orden y mismas barreras que AutorizacionSubencargados.ActorDePlataformaAsync.
        if (await sesionPrivilegiada.ObtenerAsync(cancellationToken) is not null)
            return Result.Fallo(ErroresRotacionClaveFirma.SoloActorDePlataforma);
        if (await usuarioActual.ObtenerUsuarioActualIdAsync() is not { } actorId)
            return Result.Fallo(ErroresRotacionClaveFirma.SinUsuario);
        if (!await autorizacion.PuedeGlobalmenteAsync(actorId, cancellationToken))
            return Result.Fallo(ErroresRotacionClaveFirma.SoloActorDePlataforma);
        if (!await usuarioActual.TieneDobleFactorActivoAsync())
            return Result.Fallo(ErroresRotacionClaveFirma.SinDobleFactor);
        if (!await usuarioActual.SuperoTotpEnSesionAsync())
            return Result.Fallo(ErroresRotacionClaveFirma.TotpNoVerificado);

        var accion = request.Emergencia
            ? AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales
            : AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales;
        var kidNuevo = llavero.NuevoKid();
        var detalle = Detalle(kidNuevo, request.Emergencia);

        return await transaccion.EjecutarAsync(async ct =>
        {
            writer.AnadirRegistroAuditoria(RegistroAuditoriaPlataforma.Registrar(
                actorId, accion, request.Motivo, segundoFactorVerificado: true, reloj.GetUtcNow().UtcDateTime,
                detalle: detalle));

            // La base repite la autorización (RLS de RegistrosAuditoriaPlataforma). Si la niega, lanza y no se rota.
            await unitOfWork.SaveChangesAsync(ct);

            try
            {
                if (request.Emergencia)
                    llavero.RotarDeEmergencia(kidNuevo);
                else
                    llavero.Rotar(kidNuevo);
            }
            catch (InvalidOperationException)
            {
                return Result.Fallo(ErroresRotacionClaveFirma.LlaveroIlegible); // deshace la fila de auditoría
            }

            return Result.Exito();
        }, cancellationToken);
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
