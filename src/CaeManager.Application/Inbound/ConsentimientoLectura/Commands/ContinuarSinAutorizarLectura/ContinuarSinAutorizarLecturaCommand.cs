using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura;

/// <summary>
/// El Administrador de la Empresa contratista cierra la ventana del primer acceso sin dar la autorización única. Deja
/// constancia para no volver a ofrecérsela a su organización con esa versión del texto; no da ni quita lectura a nadie, y
/// sigue pudiendo autorizar desde «Quién lee mis documentos».
/// </summary>
/// <param name="VersionTexto">La versión de la autorización única que se mostró.</param>
/// <param name="AutorizanteMostrada">La razón social y el CIF que figuraban en el texto leído.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record ContinuarSinAutorizarLecturaCommand(string VersionTexto, EmpresaAutorizanteTec AutorizanteMostrada) : ICommand;

public class ContinuarSinAutorizarLecturaCommandValidator : AbstractValidator<ContinuarSinAutorizarLecturaCommand>
{
    public ContinuarSinAutorizarLecturaCommandValidator()
    {
        RuleFor(c => c.VersionTexto).NotEmpty().MaximumLength(ConsentimientoLecturaDocumental.LongitudMaximaVersionTexto);
    }
}

/// <summary>
/// La misma autoridad, disponibilidad, versión e identificación que <c>DarConsentimientoLecturaCommand</c>, y su mismo candado:
/// de dos Administradores que responden a la vez lo contrario, gana el primero y el segundo recibe un error. Si los dos
/// continúan sin autorizar, queda una sola constancia y los dos terminan bien.
/// </summary>
public class ContinuarSinAutorizarLecturaCommandHandler(
    IConsentimientoLecturaRepository repositorio,
    ICurrentUserService currentUserService,
    TimeProvider reloj,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    IConsentimientoLecturaQueryContext contexto,
    ITransaccionDeComando transaccion,
    ITenantsQueryContext tenants,
    DisponibilidadAutorizacionUnica? publicacion = null)
    : IRequestHandler<ContinuarSinAutorizarLecturaCommand, Result>
{
    public async Task<Result> Handle(ContinuarSinAutorizarLecturaCommand request, CancellationToken cancellationToken)
    {
        // Sin autoridad no se abre transacción ni se espera por el candado.
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        return autoridad.EsFallido
            ? Result.Fallo(autoridad.Error)
            : await transaccion.EjecutarAsync(ct => RegistrarAsync(request, ct), cancellationToken);
    }

    private Task<Result<Guid>> ComprobarAutoridadAsync(CancellationToken cancellationToken) =>
        AutoridadAutorizacionUnica.ComprobarAsync(autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService,
            tenantActual, administradorDelTenant, cancellationToken);

    private async Task<Result> RegistrarAsync(ContinuarSinAutorizarLecturaCommand request, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } tenantId)
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);

        await repositorio.TomarCandadoDeDecisionAsync(tenantId, cancellationToken);

        // Mientras se esperaba el candado, la cuenta pudo perder el rol o desactivarse.
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo(autoridad.Error);

        // Y su Tenant, quedar con las escrituras bloqueadas.
        if (await AutoridadAutorizacionUnica.BloqueoDeEscrituraAsync(tenants, tenantId, cancellationToken) is { } bloqueo)
            return Result.Fallo(bloqueo);

        if (publicacion?.Disponible != true)
            return Result.Fallo(ConsentimientoLecturaErrores.NoDisponible);

        if (request.VersionTexto != TextoAutorizacionUnica.Vigente.Version
            || await EmpresaAutorizanteTec.ResolverAsync(contexto, cancellationToken) is not { } propia
            || propia != request.AutorizanteMostrada)
            return Result.Fallo(ConsentimientoLecturaErrores.TextoCambiado);

        // Con una autorización vigente, aunque sea de otra versión, decir «continuar sin autorizar» sería mentira. Va antes que
        // la constancia repetida: se pudo continuar sin autorizar y autorizar después desde «Quién lee mis documentos».
        if (await repositorio.ObtenerConsentimientoSinRevocarAsync(cancellationToken) is not null)
            return Result.Fallo(ConsentimientoLecturaErrores.YaDado);

        if (await repositorio.HuboConsentimientoDeVersionAsync(request.VersionTexto, cancellationToken))
            return Result.Fallo(ConsentimientoLecturaErrores.YaDecidido);

        if (await repositorio.ContinuoSinAutorizarAsync(request.VersionTexto, cancellationToken))
            return Result.Exito();

        repositorio.AgregarContinuacion(
            ContinuacionSinAutorizacion.Registrar(autoridad.Valor, request.VersionTexto, reloj.GetUtcNow().UtcDateTime));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
