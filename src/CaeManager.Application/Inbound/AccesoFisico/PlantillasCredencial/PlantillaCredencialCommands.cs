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

// Plantilla de credencial del Tenant TCE (plan de control de acceso físico, AF-16a; tarjeta 42). Sin pantalla: la pantalla y
// que el carné la lea son AF-16b. Autorización como las demás escrituras de configuración Inbound del Tenant TCE:
// GestionarInbound por la puerta IAutorizacionInbound como primera orden (el rol Control de acceso y el lado del Tenant TEC,
// con papel Outbound, no la tienen) y, porque la plantilla vale para todo el Tenant TCE, alcanzar el Tenant entero, como las
// plantillas de requisitos por Actividad o por riesgo (PlantillaRequisitosAutorizacion): una cartera acotada no decide lo
// que llevan los carnés de los Centros de otro Gestor CAE.

/// <summary>Sustituye la configuración entera; la crea si el Tenant TCE todavía no tenía ninguna.</summary>
/// <param name="CamposOpcionales">Los activos, de la lista cerrada <see cref="CampoOpcionalCredencial"/>.</param>
/// <param name="TextoLibre">Solo con <see cref="CampoOpcionalCredencial.TextoLibre"/> activo; si no, se descarta.</param>
[AreaDelEncargo("ContratosAcceso")]
public record CrearOActualizarPlantillaCredencialCommand(
    IReadOnlyList<CampoOpcionalCredencial> CamposOpcionales, string? TextoLibre) : ICommand, IComandoInbound;

public class CrearOActualizarPlantillaCredencialCommandValidator : AbstractValidator<CrearOActualizarPlantillaCredencialCommand>
{
    public CrearOActualizarPlantillaCredencialCommandValidator()
    {
        RuleFor(c => c.CamposOpcionales).NotNull();
        RuleForEach(c => c.CamposOpcionales).IsInEnum();
        RuleFor(c => c.TextoLibre).MaximumLength(PlantillaCredencial.LongitudMaximaTextoLibre);
    }
}

public static class PlantillaCredencialErrores
{
    public static readonly Error SinAlcance = Error.Crear(
        "PlantillaCredencial.SinAlcance",
        "La plantilla de credencial vale para toda la organización: cambiarla exige alcanzar todos sus Centros.");

    public static readonly Error Conflicto = Error.Crear(
        "PlantillaCredencial.Conflicto", "Otra persona ha cambiado la plantilla de credencial a la vez. Vuelve a abrirla.");

    public static Error Invalida(string mensaje) => Error.Crear("PlantillaCredencial.Invalida", mensaje);
}

public class CrearOActualizarPlantillaCredencialCommandHandler(
    IPlantillaCredencialRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CrearOActualizarPlantillaCredencialCommand, Result>
{
    public async Task<Result> Handle(CrearOActualizarPlantillaCredencialCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken))
            return Result.Fallo(PlantillaCredencialErrores.SinAlcance);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var ahora = reloj.GetUtcNow().UtcDateTime;
        try
        {
            if (await repositorio.ObtenerAsync(cancellationToken) is { } existente)
                existente.Configurar(request.CamposOpcionales, request.TextoLibre, usuarioId, ahora);
            else
                repositorio.Agregar(PlantillaCredencial.Crear(request.CamposOpcionales, request.TextoLibre, usuarioId, ahora));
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
            // Dos altas a la vez (el índice único en TenantId deja pasar una) o dos ediciones sobre la misma versión.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(PlantillaCredencialErrores.Conflicto);
        }

        return Result.Exito();
    }
}
