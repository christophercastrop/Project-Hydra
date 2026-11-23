using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.IngresosTec;

/// <summary>
/// Un ingreso de un Trabajador del Tenant TEC en un Centro de un Tenant TCE (tarjeta 44): la entrada y, si la hay, su salida,
/// con el medio de cada una. <see cref="TenantTceNombre"/> es el nombre del Tenant TCE, la organización que registró el
/// ingreso en su bitácora. Sin quién registró ni el veredicto (P-4). El nombre sale del propio Trabajador del Tenant TEC.
/// </summary>
public sealed record IngresoTecDto(
    Guid TenantTceId,
    string TenantTceNombre,
    Guid CentroId,
    string CentroNombre,
    Guid TrabajadorId,
    string TrabajadorNombre,
    DateTime EntradaUtc,
    MedioRegistroAcceso MedioEntrada,
    DateTime? SalidaUtc,
    MedioRegistroAcceso? MedioSalida);

/// <summary>
/// Los ingresos de los Trabajadores del Tenant TEC activo entre <paramref name="Desde"/> y <paramref name="Hasta"/>, días
/// peninsulares de la entrada, ambos incluidos (AF-15). Los ingresos salen de la lectura entre Tenants
/// <see cref="ILectorIngresosTec"/> (gate D10, solo origen el Tenant TEC, P-4); el nombre sale del propio Trabajador del
/// Tenant TEC, no de la instantánea del Tenant TCE. Un Trabajador eliminado o anonimizado no da filas, como en el carné.
///
/// <para>
/// Solo para quien tiene la capacidad ParticipanteTec y es Administrador del Tenant TEC, como <c>ObtenerCarnesTecQuery</c>:
/// su alcance de datos es el Tenant entero, así que no recorta por cartera. Para el resto, lista vacía. Con el rango al
/// revés, también vacía y sin leer.
/// </para>
///
/// <para>
/// <b>Amplitud.</b> Como mucho <see cref="DiasMaximos"/> días, ambos extremos incluidos (un trimestre): la lectura no pagina y
/// la pantalla pinta todas las filas. Un rango más amplio lo rechaza <see cref="ObtenerIngresosTecQueryValidator"/> antes de
/// llegar al handler, y el handler, si se le llama sin el pipeline, devuelve la lista vacía sin leer.
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerIngresosTecQuery(DateOnly Desde, DateOnly Hasta) : IRequest<IReadOnlyList<IngresoTecDto>>
{
    /// <summary>Días que puede abarcar el rango, contando el primero y el último.</summary>
    public const int DiasMaximos = 92;

    /// <summary>Días del rango, contando el primero y el último; cero o menos con el rango al revés.</summary>
    public static int DiasDelRango(DateOnly desde, DateOnly hasta) => hasta.DayNumber - desde.DayNumber + 1;
}

/// <summary>Rechaza el rango de más de <see cref="ObtenerIngresosTecQuery.DiasMaximos"/> días antes de leer nada.</summary>
public class ObtenerIngresosTecQueryValidator : AbstractValidator<ObtenerIngresosTecQuery>
{
    public ObtenerIngresosTecQueryValidator()
    {
        RuleFor(q => q)
            .Must(q => ObtenerIngresosTecQuery.DiasDelRango(q.Desde, q.Hasta) <= ObtenerIngresosTecQuery.DiasMaximos)
            .WithName("Hasta")
            .WithMessage($"El rango no puede abarcar más de {ObtenerIngresosTecQuery.DiasMaximos} días.");
    }
}

public class ObtenerIngresosTecQueryHandler(
    ILectorIngresosTec lector,
    ITrabajadoresQueryContext trabajadoresContext,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerIngresosTecQuery, IReadOnlyList<IngresoTecDto>>
{
    public async Task<IReadOnlyList<IngresoTecDto>> Handle(ObtenerIngresosTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return [];

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return [];

        if (request.Hasta < request.Desde
            || ObtenerIngresosTecQuery.DiasDelRango(request.Desde, request.Hasta) > ObtenerIngresosTecQuery.DiasMaximos)
            return [];

        var filas = await lector.IngresosAsync(request.Desde, request.Hasta, cancellationToken);
        if (filas.Count == 0)
            return [];

        var trabajadorIds = filas.Select(f => f.TrabajadorOrigenId).Distinct().ToList();
        var nombres = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => new { t.Id, t.Nombre, t.Apellidos })
            .ToDictionaryAsync(t => t.Id, t => $"{t.Nombre} {t.Apellidos}".Trim(), cancellationToken);

        return filas
            .Where(f => nombres.ContainsKey(f.TrabajadorOrigenId))
            .Select(f => new IngresoTecDto(
                f.TenantTceId, f.TenantTceNombre, f.CentroId, f.CentroNombre, f.TrabajadorOrigenId, nombres[f.TrabajadorOrigenId],
                f.EntradaUtc, f.MedioEntrada, f.SalidaUtc, f.MedioSalida))
            .ToList();
    }
}
