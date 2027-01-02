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

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;

/// <summary>
/// El Tenant TEC, Tenant propietario de sus Documentos, da el consentimiento único de lectura documental (CA-22, D-5):
/// todos los Tenants TCE con los que tenga un contrato de acceso aceptado pueden leerlos, también los futuros, salvo los
/// que tengan una revocación vigente. No devuelve el id del consentimiento: no le hace falta a nadie y nunca sale del
/// Tenant TEC.
/// </summary>
/// <remarks>
/// El servidor vuelve a comprobar la publicación, la versión y la identificación de la Empresa propia
/// en la transacción de concesión (B9-1), también para llamadas directas y diálogos abiertos antes de un cambio.
/// </remarks>
/// <param name="VersionTexto">La versión de la autorización única que se mostró y se aceptó.</param>
/// <param name="AutorizanteMostrada">La Empresa propia elegida, con la razón social y el CIF del texto leído.</param>
/// <param name="DesdePrimerAcceso">
/// Si viene de la ventana del primer acceso, que solo vale mientras la organización no haya respondido a esa versión: una
/// ventana que quedó abierta no reactiva lo que otra persona revocó ni contradice a quien continuó sin autorizar. Desde
/// «Quién lee mis documentos» se puede autorizar en los dos casos.
/// </param>
[AreaDelEncargo("AutorizacionesLectura")]
public record DarConsentimientoLecturaCommand(
    string VersionTexto, EmpresaAutorizanteTec AutorizanteMostrada, bool DesdePrimerAcceso = false) : ICommand;

public class DarConsentimientoLecturaCommandValidator : AbstractValidator<DarConsentimientoLecturaCommand>
{
    public DarConsentimientoLecturaCommandValidator()
    {
        RuleFor(c => c.VersionTexto).NotEmpty().MaximumLength(ConsentimientoLecturaDocumental.LongitudMaximaVersionTexto);
    }
}

/// <summary>
/// Solo una cuenta Administrador del propio Tenant TEC, con su propia sesión (<see cref="AutoridadAutorizacionUnica"/>; Chris,
/// 2026-12-03, B9-2): ni el Administrador de un Operador CAE externo que opera el Tenant, ni con encargo pleno, ni bajo
/// impersonación o Sesión Privilegiada. La autoridad se vuelve a comprobar dentro de la transacción, después del candado que
/// comparte con <c>ContinuarSinAutorizarLecturaCommand</c>. Las revocaciones por Tenant TCE vigentes no se tocan: sobreviven a
/// una revocación global seguida de un consentimiento nuevo (regla confirmada por Chris, 2026-12-02).
/// </summary>
public class DarConsentimientoLecturaCommandHandler(
    IConsentimientoLecturaRepository repositorio,
    ICurrentUserService currentUserService,
    TimeProvider reloj,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    IDescarteCambiosPendientes descarteCambios,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    IConsentimientoLecturaQueryContext contexto,
    ITransaccionDeComando transaccion,
    ITenantsQueryContext tenants,
    DisponibilidadAutorizacionUnica? publicacion = null)
    : IRequestHandler<DarConsentimientoLecturaCommand, Result>
{
    public async Task<Result> Handle(DarConsentimientoLecturaCommand request, CancellationToken cancellationToken)
    {
        // Sin autoridad no se abre transacción ni se espera por el candado.
        var autoridad = await ComprobarAutoridadAsync(cancellationToken);
        return autoridad.EsFallido
            ? Result.Fallo(autoridad.Error)
            : await transaccion.EjecutarConRecuperacionAsync(ct => ConcederAsync(request, ct), cancellationToken);
    }

    private Task<Result<Guid>> ComprobarAutoridadAsync(CancellationToken cancellationToken) =>
        AutoridadAutorizacionUnica.ComprobarAsync(autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService,
            tenantActual, administradorDelTenant, cancellationToken);

    private async Task<Result> ConcederAsync(DarConsentimientoLecturaCommand request, CancellationToken cancellationToken)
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
            || !await EmpresaAutorizanteTec.SigueDisponibleAsync(contexto, request.AutorizanteMostrada, cancellationToken))
            return Result.Fallo(ConsentimientoLecturaErrores.TextoCambiado);

        // El índice único filtrado IX_ConsentimientosLectura_UnoSinRevocarPorTenant cierra la carrera entre dos altas.
        if (await repositorio.ObtenerConsentimientoSinRevocarAsync(cancellationToken) is not null)
            return Result.Fallo(ConsentimientoLecturaErrores.YaDado);

        if (request.DesdePrimerAcceso
            && (await repositorio.HuboConsentimientoDeVersionAsync(request.VersionTexto, cancellationToken)
                || await repositorio.ContinuoSinAutorizarAsync(request.VersionTexto, cancellationToken)))
            return Result.Fallo(ConsentimientoLecturaErrores.YaDecidido);

        ConsentimientoLecturaDocumental consentimiento;
        try
        {
            consentimiento = ConsentimientoLecturaDocumental.Otorgar(
                autoridad.Valor, request.VersionTexto, reloj.GetUtcNow().UtcDateTime, request.AutorizanteMostrada.EmpresaId);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(ConsentimientoLecturaErrores.Invalido(ex.Message));
        }

        repositorio.AgregarConsentimiento(consentimiento);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
        {
            // Dos altas a la vez: el índice único filtrado IX_ConsentimientosLectura_UnoSinRevocarPorTenant deja pasar una.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(ConsentimientoLecturaErrores.YaDado);
        }

        return Result.Exito();
    }
}
