using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.AccesoFisico;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial;

/// <summary>Lectura de la plantilla de credencial del Tenant activo (AF-16a). Solo lectura: la escribe el comando.</summary>
public interface IPlantillaCredencialQueryContext
{
    IQueryable<PlantillaCredencial> PlantillasCredencial { get; }
}

/// <param name="EsPorOmision">El Tenant TCE no ha guardado ninguna: el carné lleva solo los campos fijos.</param>
/// <param name="Version">La que el comando espera de vuelta; nula en la de por omisión.</param>
public sealed record PlantillaCredencialDto(
    IReadOnlyList<string> CamposFijos,
    IReadOnlyList<CampoOpcionalCredencial> CamposOpcionales,
    string? TextoLibre,
    bool EsPorOmision,
    DateTime? ActualizadaEnUtc,
    Guid? Version,
    ColorCarne Color = ColorCarne.Azul);

/// <summary>
/// La plantilla de credencial del Tenant TCE activo, o la de por omisión si no hay ninguna guardada. Nulo sin
/// <see cref="CapacidadInbound.LeerInbound"/> o desde fuera del lado de gestión. Es configuración del Tenant entero, no datos
/// de una cartera: la ve todo el lado de gestión, como las plantillas de requisitos por Actividad o por riesgo.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerPlantillaCredencialQuery : IRequest<PlantillaCredencialDto?>;

public class ObtenerPlantillaCredencialQueryHandler(
    IPlantillaCredencialQueryContext contexto,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerPlantillaCredencialQuery, PlantillaCredencialDto?>
{
    public async Task<PlantillaCredencialDto?> Handle(ObtenerPlantillaCredencialQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var guardada = await contexto.PlantillasCredencial.SingleOrDefaultAsync(cancellationToken);
        var plantilla = guardada ?? PlantillaCredencial.PorOmision();
        return new PlantillaCredencialDto(
            PlantillaCredencial.CamposFijos, plantilla.CamposOpcionales, plantilla.TextoLibre, guardada is null,
            guardada?.ActualizadaEnUtc, guardada?.Version, plantilla.Color);
    }
}
