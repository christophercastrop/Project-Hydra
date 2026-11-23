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

// Plantilla de credencial del Tenant TCE (plan de control de acceso físico, AF-16a; tarjeta 42). La pantalla es AF-16b
// (Web, Features/Inbound/AccesoFisico/Pages/PlantillaCredencialPagina.razor); que el carné del Tenant TEC la lea exige ampliar
// app_inbound_tec_credenciales() y queda fuera de AF-16b. Autorización como las demás escrituras de configuración Inbound del Tenant TCE:
// GestionarInbound por la puerta IAutorizacionInbound como primera orden (el rol Control de acceso y el lado del Tenant TEC,
// con papel Outbound, no la tienen) y, porque la plantilla vale para todo el Tenant TCE, alcanzar el Tenant entero, como las
// plantillas de requisitos por Actividad o por riesgo (PlantillaRequisitosAutorizacion): una cartera acotada no decide lo
// que llevan los carnés de los Centros de otro Gestor CAE.

/// <summary>Sustituye la configuración entera; la crea si el Tenant TCE todavía no tenía ninguna.</summary>
/// <param name="CamposOpcionales">Los activos, de la lista cerrada <see cref="CampoOpcionalCredencial"/>.</param>
/// <param name="TextoLibre">Solo con <see cref="CampoOpcionalCredencial.TextoLibre"/> activo; si no, se descarta.</param>
/// <param name="VersionEsperada">
/// La <see cref="EntidadBase.Version"/> que se vio en pantalla (<see cref="PlantillaCredencialDto.Version"/>), o nulo si se vio
/// la de por omisión: entonces se espera un alta y, si otra persona ya guardó una, es conflicto. Así dos personas con la
/// pantalla abierta no se pisan en silencio (<see cref="ConcurrenciaOptimista"/>).
/// </param>
[AreaDelEncargo("ContratosAcceso")]
public record CrearOActualizarPlantillaCredencialCommand(
    IReadOnlyList<CampoOpcionalCredencial> CamposOpcionales, string? TextoLibre, Guid? VersionEsperada)
    : ICommand, IComandoInbound;

public class CrearOActualizarPlantillaCredencialCommandValidator : AbstractValidator<CrearOActualizarPlantillaCredencialCommand>
{
    public CrearOActualizarPlantillaCredencialCommandValidator()
    {
        RuleFor(c => c.CamposOpcionales).NotNull();
        RuleForEach(c => c.CamposOpcionales).IsInEnum();
        // Como el dominio: el texto solo cuenta con su campo activo, y se mide recortado.
        RuleFor(c => c.TextoLibre!.Trim())
            .NotEmpty()
            .MaximumLength(PlantillaCredencial.LongitudMaximaTextoLibre)
            .OverridePropertyName(nameof(CrearOActualizarPlantillaCredencialCommand.TextoLibre))
            .When(c => c.CamposOpcionales?.Contains(CampoOpcionalCredencial.TextoLibre) == true && c.TextoLibre is not null);
        RuleFor(c => c.TextoLibre)
            .NotNull()
            .When(c => c.CamposOpcionales?.Contains(CampoOpcionalCredencial.TextoLibre) == true);
        // Guid.Empty desactivaría la comprobación de ConcurrenciaOptimista: o nulo (alta) o la versión vista.
        RuleFor(c => c.VersionEsperada).NotEqual(Guid.Empty);
    }
}

public static class PlantillaCredencialErrores
{
    public static readonly Error SinAlcance = Error.Crear(
        "PlantillaCredencial.SinAlcance",
        "La plantilla de credencial vale para toda la organización: cambiarla exige alcanzar todos sus Centros.");

    // Un único error de conflicto, con el código común de ConcurrenciaOptimista, para los cuatro caminos (alta que ya existe,
    // edición de una que ya no existe, versión vista distinta y choque al guardar): la pantalla lo distingue por ese código,
    // como en el resto de agregados editables, y no por uno propio de la plantilla.
    public static readonly Error Conflicto = Error.Crear(
        ConcurrenciaOptimista.CodigoConflicto,
        "Otra persona ha cambiado la plantilla de credencial mientras la editabas. Vuelve a abrirla para ver los cambios y aplica los tuyos de nuevo.");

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
        var existente = await repositorio.ObtenerAsync(cancellationToken);

        // Se vio la de por omisión y otra persona ya guardó una, o se vio una guardada que ya no existe: conflicto.
        if ((existente is null) != (request.VersionEsperada is null))
            return Result.Fallo(PlantillaCredencialErrores.Conflicto);
        if (existente is not null
            && ConcurrenciaOptimista.Verificar(existente, request.VersionEsperada!.Value, "la plantilla de credencial") is not null)
            return Result.Fallo(PlantillaCredencialErrores.Conflicto);

        try
        {
            if (existente is not null)
                existente.Configurar(request.CamposOpcionales, request.TextoLibre, usuarioId, ahora);
            else
                repositorio.Agregar(PlantillaCredencial.Crear(request.CamposOpcionales, request.TextoLibre, usuarioId, ahora));
        }
        catch (InvalidOperationException ex)
        {
            // Solo la invariante del dominio: la lectura de arriba queda fuera, para no responder un fallo de
            // infraestructura como si fuera de validación.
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
