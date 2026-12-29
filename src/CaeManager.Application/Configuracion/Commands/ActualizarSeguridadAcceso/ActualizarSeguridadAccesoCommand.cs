using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Configuracion.Commands.ActualizarSeguridadAcceso;

/// <summary>La lectura que originó la edición y el valor que se quiere guardar.</summary>
public sealed record CambioSeguridad<T>(T Visto, T Nuevo);

/// <summary>
/// Solo se envían los ajustes editados. Si se editan ambos, se confirman juntos o ninguno.
/// Plazo de inactividad y exigencia de segundo factor del Tenant actual (decisión del 2026-10-28;
/// ASVS 4.0.3 V3.3.2, V2.8). Va aparte del resto de <c>/configuracion</c> porque desde aquí solo lo
/// puede cambiar el Administrador del Tenant (<see cref="AutoridadSeguridadAcceso"/>). Las sesiones
/// lo reciben en la siguiente revalidación de su sello, en un minuto como mucho. Acortar el plazo sube además la
/// generación de la política de la extensión (<see cref="ParametroSistema.GeneracionPoliticaExtension"/>, #2294): todas
/// las credenciales de la extensión emitidas antes para este Tenant quedan vencidas para siempre, en su siguiente uso.
///
/// <para>
/// No es el único escritor de la exigencia de segundo factor: un Actor de Plataforma TALVEG la cambia
/// también, y solo ella, desde una Sesión Privilegiada con la capacidad
/// <c>AjusteSegundoFactorTenant</c> (<c>CambiarSegundoFactorDelTenantPorPlataformaCommand</c>,
/// decisiones del 2026-11-08). El plazo de inactividad solo lo escribe este comando.
/// </para>
/// </summary>
[AreaDelEncargo("Configuracion")]
public record ActualizarSeguridadAccesoCommand(
    CambioSeguridad<int>? Plazo, CambioSeguridad<bool>? SegundoFactor) : ICommand;

public class ActualizarSeguridadAccesoCommandValidator : AbstractValidator<ActualizarSeguridadAccesoCommand>
{
    public ActualizarSeguridadAccesoCommandValidator()
    {
        RuleFor(c => c.Plazo!.Nuevo)
            .InclusiveBetween(ParametroSistema.MinimoMinutosInactividadSesion, ParametroSistema.MaximoMinutosInactividadSesion)
            .WithMessage($"Introduce un valor entre {ParametroSistema.MinimoMinutosInactividadSesion} y {ParametroSistema.MaximoMinutosInactividadSesion} minutos.")
            .When(c => c.Plazo is not null);
    }
}

public class ActualizarSeguridadAccesoCommandHandler(
    ITenantActual tenantActual,
    ICurrentUserService currentUserService,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ITenantsQueryContext tenants,
    IParametroSistemaRepository repositorio,
    IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion)
    : IRequestHandler<ActualizarSeguridadAccesoCommand, Result>
{
    public static readonly Error SinAjustes = Error.Crear(
        "ParametroSistema.SinFila", "No se encuentran los ajustes de seguridad de esta organización.");

    public static readonly Error Conflicto = Error.Crear(
        "SeguridadAcceso.Conflicto", "Alguien ha cambiado un ajuste que estabas editando. Conservas lo escrito. Revisa el valor actual antes de volver a guardar.");

    public async Task<Result> Handle(ActualizarSeguridadAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadSeguridadAcceso.PuedeEditarAsync(
                tenantActual, currentUserService, administradorDelTenant, tenants, cancellationToken))
            return Result.Fallo(AutoridadSeguridadAcceso.SoloAdministradorDelTenant);

        if (request is { Plazo: null, SegundoFactor: null })
            return Result.Fallo(Error.Crear("SeguridadAcceso.SinCambios", "No hay cambios que guardar."));

        // El bloqueo también serializa con la Sesión Privilegiada. Si la lectura ya no coincide,
        // la transacción revierte también la posible subida de generación del plazo.
        return await transaccion.EjecutarConcesionAsync(async ct =>
        {
            if (!await repositorio.SubirGeneracionPoliticaExtensionSiAcortaAsync(request.Plazo?.Nuevo, ct))
                return Result.Fallo(SinAjustes);

            var parametros = await repositorio.ObtenerAsync(ct);
            if ((request.Plazo is { } plazo &&
                 plazo.Visto != ParametroSistema.MinutosInactividadSesionVigentes(parametros.MinutosInactividadSesion)) ||
                (request.SegundoFactor is { } factor && factor.Visto != parametros.ExigeSegundoFactorTodosLosPerfiles))
                return Result.Fallo(Conflicto);

            try
            {
                parametros.ActualizarSeguridadAcceso(request.Plazo?.Nuevo, request.SegundoFactor?.Nuevo);
            }
            catch (ArgumentException ex)
            {
                return Result.Fallo(Error.Crear("ParametroSistema.Invalido", ex.Message));
            }

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);
    }
}
