using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Configuracion.Commands.ActualizarSeguridadAcceso;

/// <summary>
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
public record ActualizarSeguridadAccesoCommand(int MinutosInactividadSesion, bool ExigeSegundoFactorTodosLosPerfiles) : ICommand;

public class ActualizarSeguridadAccesoCommandValidator : AbstractValidator<ActualizarSeguridadAccesoCommand>
{
    public ActualizarSeguridadAccesoCommandValidator()
    {
        RuleFor(c => c.MinutosInactividadSesion)
            .InclusiveBetween(ParametroSistema.MinimoMinutosInactividadSesion, ParametroSistema.MaximoMinutosInactividadSesion)
            .WithMessage($"Introduce un valor entre {ParametroSistema.MinimoMinutosInactividadSesion} y {ParametroSistema.MaximoMinutosInactividadSesion} minutos.");
    }
}

public class ActualizarSeguridadAccesoCommandHandler(
    ITenantActual tenantActual,
    ICurrentUserService currentUserService,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ITenantsQueryContext tenants,
    IParametroSistemaRepository repositorio,
    IUnitOfWork unitOfWork)
    : IRequestHandler<ActualizarSeguridadAccesoCommand, Result>
{
    public async Task<Result> Handle(ActualizarSeguridadAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await AutoridadSeguridadAcceso.PuedeEditarAsync(
                tenantActual, currentUserService, administradorDelTenant, tenants, cancellationToken))
            return Result.Fallo(AutoridadSeguridadAcceso.SoloAdministradorDelTenant);

        var parametros = await repositorio.ObtenerAsync(cancellationToken);

        try
        {
            parametros.ActualizarSeguridadAcceso(request.MinutosInactividadSesion, request.ExigeSegundoFactorTodosLosPerfiles);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("ParametroSistema.Invalido", ex.Message));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
