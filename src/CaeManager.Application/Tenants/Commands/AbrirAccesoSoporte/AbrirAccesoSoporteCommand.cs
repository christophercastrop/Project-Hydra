using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Tenants.Commands.AbrirAccesoSoporte;

/// <summary>
/// Abre una ventana de acceso de soporte al tenant de un cliente: es el paso
/// que convierte una delegación aprovisionada —y apagada— en acceso real.
///
/// Exige motivo y duración porque es Hydra entrando en datos de los que
/// responde el cliente. Ese par es lo que permite responder después "entramos
/// del día X al Y por la incidencia Z".
///
/// Abrir y cerrar la ventana retiran las filas de las demás personas.
/// </summary>
/// <summary>
/// <paramref name="Rol"/> es con qué permisos se entra en los datos del Tenant
/// propietario. Solo se admite <c>Consulta</c> —solo lectura— (decisión D-2,
/// 2026-08-29): Soporte TALVEG mira para diagnosticar, no modifica datos de
/// otra organización.
/// </summary>
[AreaDelEncargo("Tenants")]
public record AbrirAccesoSoporteCommand(
    Guid DelegacionTenantId, string Motivo, int HorasDeVentana, string Rol = RolesSoporte.SoloLectura) : ICommand;

/// <summary>
/// Roles con los que puede entrar Soporte TALVEG: solo el de lectura. Soporte
/// TALVEG no es un Operador CAE ni un Gestor CAE. La regla vale para toda
/// delegación de propósito Soporte, venga la asignación de donde venga: la
/// resolución del rol efectivo (<c>CurrentUserService</c>) devuelve siempre
/// <see cref="SoloLectura"/> en ellas, también si la fila guarda otro rol.
/// </summary>
public static class RolesSoporte
{
    public const string SoloLectura = "Consulta";

    public static readonly string[] Admitidos = [SoloLectura];
}

public class AbrirAccesoSoporteCommandValidator : AbstractValidator<AbrirAccesoSoporteCommand>
{
    /// <summary>
    /// DEC-43 (2026-09-02): el mismo techo de cuatro horas absolutas que rige
    /// <c>SesionPrivilegiada.VentanaMaxima</c> (plano 3) aplica aquí también.
    ///
    /// Esta vía es anterior a ese agregado — abre el acceso activando una
    /// <see cref="CaeManager.Domain.Tenants.DelegacionTenant"/> con
    /// <c>ActivarParaSoporte</c>, no una <c>SesionPrivilegiada</c> — pero sigue
    /// siendo un camino de producción en uso (<c>Delegaciones.razor</c>) para
    /// que un Actor de Plataforma entre en el tenant de un cliente. Por eso la
    /// regla de DEC-43 —ninguna activación privilegiada puntual de más de 4
    /// horas, sin excepción por vía— tiene que cumplirse también aquí.
    ///
    /// No se referencia la constante del otro agregado para no acoplar la
    /// feature <c>Tenants</c> al dominio de <c>Plataforma</c>: se fija el mismo
    /// valor por separado, y un test cruzado
    /// (<c>VentanaDePrivilegioCuatroHorasTests</c> en
    /// <c>CaeManager.Application.Tests</c>) falla si alguna vez divergen.
    /// </summary>
    public const int MaximoHorasDeVentana = 4;

    public AbrirAccesoSoporteCommandValidator()
    {
        RuleFor(c => c.DelegacionTenantId).NotEmpty();

        RuleFor(c => c.Motivo)
            .NotEmpty().WithMessage("Indica por qué necesitas entrar en los datos de esta organización.")
            .MaximumLength(500);

        RuleFor(c => c.HorasDeVentana)
            .InclusiveBetween(1, MaximoHorasDeVentana)
            .WithMessage($"La ventana de acceso debe estar entre 1 y {MaximoHorasDeVentana} horas.");

        RuleFor(c => c.Rol)
            .Must(rol => RolesSoporte.Admitidos.Contains(rol))
            .WithMessage("Ese rol no está disponible para un acceso de soporte.");
    }
}

public class AbrirAccesoSoporteCommandHandler(
    IDelegacionTenantRepository repositorio,
    IAsignacionOperadorDelegadoRepository asignacionRepositorio,
    ITenantsQueryContext dbContext,
    IRegistroActividadSoporteRepository registroRepositorio,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion)
    : IRequestHandler<AbrirAccesoSoporteCommand, Result>
{
    private static readonly Error NoEncontrada =
        Error.Crear("DelegacionTenant.NoEncontrada", "No encontramos esa delegación de soporte.");

    public async Task<Result> Handle(AbrirAccesoSoporteCommand request, CancellationToken cancellationToken)
    {
        var delegacion = await repositorio.ObtenerPorIdAsync(request.DelegacionTenantId, cancellationToken);
        if (delegacion is null || delegacion.Proposito is not PropositoDelegacion.Soporte)
            return Result.Fallo(NoEncontrada);

        // Solo desde el tenant marcado como plataforma. Se comprueba contra el
        // tenant de ORIGEN, nunca contra ITenantActual: ese refleja el
        // Delegated Workspace activo, así que alguien operando ya un tenant
        // ajeno no puede usarlo para abrirse acceso a otros.
        //
        // Predicado compartido con CerrarAccesoSoporteCommand y con
        // EsTenantOrigenPlataformaQuery (que expone esta misma mitad del
        // criterio a Delegaciones.razor) — ver AutorizacionAccesoSoporte.
        var tenantOrigenId = await currentUserService.ObtenerTenantOrigenIdAsync();
        var esPlataforma = await AutorizacionAccesoSoporte.EsTenantOrigenPlataformaAsync(tenantOrigenId, dbContext, cancellationToken);

        if (!esPlataforma || delegacion.TenantConsultoraId != tenantOrigenId!.Value)
            return Result.Fallo(NoEncontrada);

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("Soporte.SinUsuario", "No pudimos identificarte. Vuelve a iniciar sesión."));

        // 2FA obligatoria para abrir un acceso de soporte (P1-13 de
        // Project-Hydra-Negocio/MATURITY_REVIEW.md): quien entra en datos de un
        // cliente ajeno con una cuenta comprometida por contraseña sola es
        // el escenario que este acceso existe precisamente para poder
        // rastrear y contener.
        if (!await currentUserService.TieneDobleFactorActivoAsync())
            return Result.Fallo(Error.Crear(
                "Soporte.SinDobleFactor", "Activa la autenticación en dos pasos en tu cuenta antes de abrir un acceso de soporte."));

        // TOTP reciente en ESTA sesión, igual que AbrirSesionPrivilegiadaCommand:
        // tener el 2FA activado no prueba que se usara para entrar. Falla en
        // cerrado si la sesión no lo superó o la verificación ya no es reciente.
        if (!await currentUserService.SuperoTotpEnSesionAsync())
            return Result.Fallo(Error.Crear(
                "Soporte.TotpNoVerificado",
                "Cierra sesión, vuelve a entrar con tu código de autenticación y abre entonces el acceso de soporte."));

        // El registro pertenece al tenant VISITADO, no al de plataforma: es el
        // cliente quien debe poder consultar qué se hizo en sus datos. Sin
        // este ámbito explícito, el interceptor lo sellaría contra Hydra y el
        // cliente no lo vería nunca. Se abre ANTES de la transacción, como en
        // DesactivarDelegacionTenantCommand: el Tenant se firma al abrirla.
        using (AmbitoTenantExplicito.Establecer(delegacion.TenantClienteId))
        {
            try
            {
                // Con recuperación: si se pierde la respuesta del COMMIT, no se repite la apertura ni se responde
                // «ya hay un acceso abierto» a quien acaba de abrirlo.
                return await transaccion.EjecutarConRecuperacionAsync(
                    ct => AbrirAsync(request, usuarioId.Value, ct), cancellationToken);
            }
            catch (ConfirmacionDeComandoInciertaException)
            {
                return Result.Fallo(AutorizacionAccesoSoporte.ConfirmacionIncierta);
            }
        }
    }

    /// <summary>
    /// Bloquea la delegación y relee su estado ANTES de decidir. Dos personas que abren a la vez se ponen en
    /// fila: la segunda espera a que la primera confirme y encuentra ya su ventana vigente y su fila. Lo que la
    /// autoridad miró fuera (propósito y extremos de la delegación) no cambia nunca, así que la relectura no la
    /// invalida.
    /// </summary>
    private async Task<Result> AbrirAsync(
        AbrirAccesoSoporteCommand request, Guid usuarioId, CancellationToken cancellationToken)
    {
        if (!await repositorio.BloquearYReleerAsync(request.DelegacionTenantId, cancellationToken))
            return Result.Fallo(NoEncontrada);
        var delegacion = await repositorio.ObtenerPorIdAsync(request.DelegacionTenantId, cancellationToken);
        if (delegacion is null)
            return Result.Fallo(NoEncontrada);

        var filasVivas = await asignacionRepositorio.ObtenerVivasDelAccesoAsync(delegacion.Id, cancellationToken);

        // La hora se toma con el bloqueo ya conseguido: la espera puede haber
        // consumido lo que quedaba de la ventana anterior.
        var ahora = DateTime.UtcNow;

        // La fila de quien abrió la ventana vigente nace con ella. Si no es de
        // quien pide abrir, la ventana es de otra persona y se dice así; si es
        // la suya, responde ActivarParaSoporte, más abajo.
        if (delegacion.EstaVigente(ahora)
            && filasVivas.Any(a => a.UsuarioId != usuarioId)
            && !filasVivas.Any(a => a.UsuarioId == usuarioId && a.CreadoEnUtc >= delegacion.ActivadaEnUtc))
            return Result.Fallo(Error.Crear(
                "Soporte.VentanaDeOtraPersona",
                "Otra persona de Soporte TALVEG tiene abierto el acceso a esta organización. " +
                "Podrás abrir el tuyo cuando lo cierre o cuando caduque."));

        try
        {
            delegacion.ActivarParaSoporte(request.Motivo, ahora.AddHours(request.HorasDeVentana), ahora);
        }
        catch (InvalidOperationException excepcion)
        {
            // La única InvalidOperationException alcanzable aquí es "ya está
            // vigente": la de Proposito ya la descarta la comprobación de
            // arriba. Se traduce a un Result legible en vez de reventar la
            // petición — mismo criterio que AbrirSesionPrivilegiadaCommandHandler.
            return Result.Fallo(Error.Crear("DelegacionTenant.YaVigente", excepcion.Message));
        }

        // Quien abre la ventana es quien va a entrar, así que se asigna aquí
        // mismo: abrir el acceso sin operador asignado dejaría la delegación
        // viva pero inservible, y obligaría a un segundo paso que nadie
        // entendería.
        //
        // Se retiran todas las filas vivas: la ventana es solo de quien la abre.
        // La propia también se rehace, porque la anterior puede llevar otro rol
        // y la ventana se abre siempre en solo lectura.
        foreach (var fila in filasVivas)
            asignacionRepositorio.Eliminar(fila);

        asignacionRepositorio.Agregar(new AsignacionOperadorDelegado(delegacion.Id, usuarioId, request.Rol));

        registroRepositorio.Agregar(RegistroActividadSoporte.PorViaHeredada(
            usuarioId, delegacion.Id, TipoActividadSoporte.AccesoConcedido,
            $"Ventana de {request.HorasDeVentana} hora(s). Motivo: {request.Motivo}"));

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
