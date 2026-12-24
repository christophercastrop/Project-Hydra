using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial;

/// <summary>
/// Cambia el color de los carnés del Tenant TCE sin tocar los campos de su plantilla; si no tenía plantilla, la crea con los campos
/// fijos y ese color. Misma autorización que <see cref="CrearOActualizarPlantillaCredencialCommand"/>.
/// </summary>
/// <param name="VersionEsperada">La versión que se vio en pantalla, o nulo si se vio la de por omisión.</param>
[AreaDelEncargo("ContratosAcceso")]
public record CambiarColorCarneCommand(ColorCarne Color, Guid? VersionEsperada) : ICommand, IComandoInbound;

public class CambiarColorCarneCommandValidator : AbstractValidator<CambiarColorCarneCommand>
{
    public CambiarColorCarneCommandValidator()
    {
        RuleFor(c => c.Color).IsInEnum();
        RuleFor(c => c.VersionEsperada).NotEqual(Guid.Empty);
    }
}

public class CambiarColorCarneCommandHandler(
    IPlantillaCredencialRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CambiarColorCarneCommand, Result>
{
    public async Task<Result> Handle(CambiarColorCarneCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken))
            return Result.Fallo(PlantillaCredencialErrores.SinAlcance);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var ahora = reloj.GetUtcNow().UtcDateTime;
        var existente = await repositorio.ObtenerAsync(cancellationToken);
        if ((existente is null) != (request.VersionEsperada is null))
            return Result.Fallo(PlantillaCredencialErrores.Conflicto);
        if (existente is not null
            && ConcurrenciaOptimista.Verificar(existente, request.VersionEsperada!.Value, "la plantilla de credencial") is { } conflicto)
            return Result.Fallo(conflicto);

        try
        {
            var plantilla = existente ?? PlantillaCredencial.Crear([], null, usuarioId, ahora);
            plantilla.CambiarColor(request.Color, usuarioId, ahora);
            if (existente is null)
                repositorio.Agregar(plantilla);
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(PlantillaCredencialErrores.Invalida(ex.Message));
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (excepcion is DbUpdateConcurrencyException
                                                   || excepcion.InnerException is DbException { SqlState: "23505" })
        {
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(PlantillaCredencialErrores.Conflicto);
        }

        return Result.Exito();
    }
}
