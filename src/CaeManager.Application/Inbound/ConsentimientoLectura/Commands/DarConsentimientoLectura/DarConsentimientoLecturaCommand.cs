using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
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
/// <param name="AutorizanteMostrada">La razón social y el CIF que figuraban en el texto leído.</param>
[AreaDelEncargo("AutorizacionesLectura")]
public record DarConsentimientoLecturaCommand(string VersionTexto, EmpresaAutorizanteTec AutorizanteMostrada) : ICommand;

public class DarConsentimientoLecturaCommandValidator : AbstractValidator<DarConsentimientoLecturaCommand>
{
    public DarConsentimientoLecturaCommandValidator()
    {
        RuleFor(c => c.VersionTexto).NotEmpty().MaximumLength(ConsentimientoLecturaDocumental.LongitudMaximaVersionTexto);
    }
}

/// <summary>
/// Solo una cuenta Administrador del propio Tenant TEC (<see cref="AutorizacionLecturaAutoridad"/>; Chris, 2026-12-03,
/// B9-2), después de la capacidad ParticipanteTec: ni el Administrador de un Operador CAE externo que opera el Tenant,
/// ni con encargo pleno. Las revocaciones por Tenant TCE vigentes no se tocan: sobreviven a una revocación global
/// seguida de un consentimiento nuevo (regla confirmada por Chris, 2026-12-02).
/// </summary>
public class DarConsentimientoLecturaCommandHandler(
    IConsentimientoLecturaRepository repositorio,
    ICurrentUserService currentUserService,
    TimeProvider reloj,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound,
    IDescarteCambiosPendientes descarteCambios,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    IConsentimientoLecturaQueryContext contexto,
    ITransaccionDeComando transaccion,
    DisponibilidadAutorizacionUnica? publicacion = null)
    : IRequestHandler<DarConsentimientoLecturaCommand, Result>
{
    public async Task<Result> Handle(DarConsentimientoLecturaCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministrador);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
                currentUserService, tenantActual, administradorDelTenant, cancellationToken))
            return Result.Fallo(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia);

        return await transaccion.EjecutarAsync(ct => ConcederAsync(request, usuarioId, ct), cancellationToken);
    }

    private async Task<Result> ConcederAsync(DarConsentimientoLecturaCommand request, Guid usuarioId, CancellationToken cancellationToken)
    {
        if (publicacion?.Disponible != true)
            return Result.Fallo(ConsentimientoLecturaErrores.NoDisponible);

        if (request.VersionTexto != TextoAutorizacionUnica.Vigente.Version
            || await EmpresaAutorizanteTec.ResolverAsync(contexto, cancellationToken) is not { } propia
            || propia != request.AutorizanteMostrada)
            return Result.Fallo(ConsentimientoLecturaErrores.TextoCambiado);

        // El índice único filtrado IX_ConsentimientosLectura_UnoSinRevocarPorTenant cierra la carrera entre dos altas.
        if (await repositorio.ObtenerConsentimientoSinRevocarAsync(cancellationToken) is not null)
            return Result.Fallo(ConsentimientoLecturaErrores.YaDado);

        ConsentimientoLecturaDocumental consentimiento;
        try
        {
            consentimiento = ConsentimientoLecturaDocumental.Otorgar(usuarioId, request.VersionTexto, reloj.GetUtcNow().UtcDateTime);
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
