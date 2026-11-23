using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;

/// <summary>
/// El carné de un Trabajador del Tenant TEC para un Tenant TCE (tarjeta 40): uno por Trabajador y Tenant TCE, nunca
/// compartido entre Tenants TCE. <see cref="Tokens"/> son los QR firmados (uno, o uno por Centro si no caben, D-8) y solo
/// llegan con <see cref="Disponible"/>; un carné no disponible no dice por qué. <see cref="FechaDatosUtc"/> es la fecha de
/// los datos que el carné enseña (D-2) y <see cref="ValidoHasta"/> el último día que firman sus QR.
/// </summary>
public sealed record CarneTecDto(
    Guid CredencialId,
    Guid TenantTceId,
    string ClienteNombre,
    Guid TrabajadorId,
    string TrabajadorNombre,
    string? Puesto,
    string EmpresaNombre,
    IReadOnlyList<string> Centros,
    bool Disponible,
    DateOnly? ValidoHasta,
    DateTime FechaDatosUtc,
    IReadOnlyList<string> Tokens);

/// <summary>
/// Los carnés de los Trabajadores del Tenant TEC activo, uno por Tenant TCE (AF-04). Las credenciales salen de la lectura entre
/// Tenants <see cref="ILectorCredencialesTec"/> (gate D10, solo origen el Tenant TEC, P-4); el nombre, el puesto y la Empresa
/// salen del propio Trabajador del Tenant TEC, no de la instantánea del Tenant TCE. Un Trabajador eliminado o anonimizado no da
/// carné. Firmar es aquí: la clave privada vive en la aplicación (AF-03).
///
/// <para>
/// Fecha máxima que se firma: el día de hoy más la ventana de descarga anticipada, sin pasar del último día del contrato en
/// ese Centro. La portería con conexión recalcula el veredicto en cada lectura (P-3); la fecha máxima solo acota la copia sin
/// conexión (D-29).
/// </para>
///
/// <para>
/// Solo para quien tiene la capacidad ParticipanteTec y es Administrador del Tenant TEC, como
/// <c>ObtenerRequerimientosTecQuery</c>: su alcance de datos es el Tenant entero, así que no recorta por cartera. Para el
/// resto, lista vacía.
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerCarnesTecQuery : IRequest<IReadOnlyList<CarneTecDto>>;

public class ObtenerCarnesTecQueryHandler(
    ILectorCredencialesTec lector,
    IFirmanteCredencialAcceso firmante,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerCarnesTecQuery, IReadOnlyList<CarneTecDto>>
{
    // shortcut: D-2 pide descargar el carné con 24 horas de antelación; Chris aún no ha confirmado la interpretación
    // (plan de control de acceso físico § 7). Un día de ventana: el carné descargado hoy vale hoy y mañana. Límite: el gate
    // D10 de app_inbound_tec_credenciales() exige que el contrato ya haya empezado, así que el carné del primer día de un
    // contrato que empieza mañana no se puede descargar hoy; va con la misma confirmación de D-2.
    public const int VentanaDescargaAnticipadaDias = 1;

    public async Task<IReadOnlyList<CarneTecDto>> Handle(ObtenerCarnesTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return [];

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return [];

        var filas = await lector.CredencialesAsync(cancellationToken);
        if (filas.Count == 0)
            return [];

        var trabajadorIds = filas.Select(f => f.TrabajadorOrigenId).Distinct().ToList();
        var trabajadores = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => new { t.Id, t.Nombre, t.Apellidos, t.Puesto, t.EmpresaId })
            .ToDictionaryAsync(t => t.Id, cancellationToken);

        var empresaIds = trabajadores.Values.Where(t => t.EmpresaId is not null).Select(t => t.EmpresaId!.Value).Distinct().ToList();
        var empresas = await empresasContext.Empresas
            .Where(e => empresaIds.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        var tope = DiaDeNegocio.Hoy().AddDays(VentanaDescargaAnticipadaDias);
        var carnes = new List<CarneTecDto>();
        foreach (var credencial in filas.GroupBy(f => f.CredencialId))
        {
            var primera = credencial.First();
            if (!trabajadores.TryGetValue(primera.TrabajadorOrigenId, out var trabajador))
                continue;

            var centros = credencial
                .Select(f => new CentroConFechaMaxima(f.CentroId, f.VigenteHasta is { } hasta && hasta < tope ? hasta : tope))
                .ToList();
            var tokens = primera.Disponible
                ? firmante.Firmar(new CredencialParaFirmar(credencial.Key, primera.Serie!.Value, centros))
                : [];

            carnes.Add(new CarneTecDto(
                credencial.Key, primera.TenantTceId, primera.TenantTceNombre, trabajador.Id,
                $"{trabajador.Nombre} {trabajador.Apellidos}".Trim(), trabajador.Puesto,
                trabajador.EmpresaId is { } empresaId ? empresas.GetValueOrDefault(empresaId) ?? string.Empty : string.Empty,
                credencial.Select(f => f.CentroNombre).ToList(),
                primera.Disponible,
                primera.Disponible ? centros.Max(c => c.FechaMaxima) : null,
                primera.FechaDatosUtc,
                tokens));
        }

        return carnes;
    }
}
