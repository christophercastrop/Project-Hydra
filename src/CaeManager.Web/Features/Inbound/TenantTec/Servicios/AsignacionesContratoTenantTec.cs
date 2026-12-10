using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>Un Trabajador asignado al contrato. <paramref name="Documento"/> llega ya enmascarado (cuatro últimos caracteres).</summary>
public sealed record AsignacionTec(Guid AsignacionId, string Trabajador, string? Puesto, string Documento, bool EsNie, bool Confirmada);

/// <summary>Un Trabajador de la Empresa contratista en el drawer «Asignar Trabajadores».</summary>
public sealed record TrabajadorAsignableTec(Guid TrabajadorId, string Trabajador, string? Puesto, bool YaAsignado);

/// <summary>
/// El contrato de acceso visto desde la Empresa contratista, con sus asignaciones (tablero 2.1). <paramref name="PuedeAsignar"/>
/// es la autoridad de los Commands de asignar: sin ella la página no ofrece «Asignar Trabajadores».
/// </summary>
public sealed record DetalleContratoTec(
    Guid ContratoAccesoId,
    Guid CentroId,
    string Centro,
    string Cliente,
    string? EmpresaPropia,
    EstadoContratoTec Estado,
    DateOnly FechaInicio,
    DateOnly? FechaFin,
    IReadOnlyList<AsignacionTec> Asignaciones,
    IReadOnlyList<TrabajadorAsignableTec> Trabajadores,
    bool PuedeAsignar = false)
{
    public int Pendientes => Asignaciones.Count(a => !a.Confirmada);
}

/// <summary>Cómo acabó «Asignar Trabajadores»: todo o nada (tablero 2.4), o sin permiso para asignar.</summary>
public enum ResultadoAsignacionTec
{
    Hecho,
    Error,
    SinPermiso,
}

/// <summary>
/// Detalle del contrato de acceso de la Empresa contratista y la asignación de sus Trabajadores (maqueta «Acceso a Centros ·
/// confirmar, asignar y emitir», tableros 2.1, 2.2 y 2.4).
/// </summary>
public interface IAsignacionesContratoTenantTec
{
    /// <summary>El contrato con sus asignaciones; null si no existe, no es de un Cliente de quien mira o quien mira no puede verlo.</summary>
    Task<DetalleContratoTec?> ObtenerAsync(Guid contratoAccesoId, CancellationToken ct = default);

    Task<ResultadoAsignacionTec> AsignarAsync(Guid contratoAccesoId, Guid centroId, IReadOnlyList<Guid> trabajadorIds, CancellationToken ct = default);
}

/// <summary>
/// Con datos reales: el detalle sale de <see cref="ObtenerAsignacionesContratoTecQuery"/> y asignar es
/// <see cref="AsignarTrabajadoresContratoAccesoCommand"/>, todo o nada. La autoridad (solo un Administrador con cuenta propia
/// del Tenant TEC) la deciden los handlers; aquí solo se traduce.
/// </summary>
public sealed class AsignacionesContratoTenantTecConBackend(IMediator mediator, IStringLocalizer<TextosInboundTenantTec> textos)
    : IAsignacionesContratoTenantTec
{
    /// <summary>
    /// Fallos que dicen que la cuenta de quien mira no puede asignar: el drawer pasa al estado «Sin permiso» de 2.4. Una Sesión
    /// Privilegiada o una impersonación no está aquí, como en <see cref="ContratosAccesoTenantTecConBackend"/>: depende de la
    /// sesión, no de la cuenta, y cae al estado de error.
    /// </summary>
    private static readonly HashSet<string> CodigosSinPermiso =
    [
        AutorizacionLecturaAutoridad.SoloAdministrador.Codigo,
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
    ];

    public async Task<DetalleContratoTec?> ObtenerAsync(Guid contratoAccesoId, CancellationToken ct = default)
    {
        var dto = await mediator.Send(new ObtenerAsignacionesContratoTecQuery(contratoAccesoId), ct);
        return dto is null
            ? null
            : new DetalleContratoTec(
                dto.ContratoAccesoId,
                dto.CentroId,
                dto.CentroNombre ?? textos["McCentroSinNombre"].Value,
                dto.NombreTce ?? textos["QlClienteSinNombre"].Value,
                dto.EmpresaPropia,
                ContratosAccesoTenantTecConBackend.Traducir(dto.Estado),
                dto.FechaInicio,
                dto.FechaFin,
                dto.Asignaciones
                    .Select(a => new AsignacionTec(a.AsignacionId, $"{a.Nombre} {a.Apellidos}".Trim(), a.Puesto, a.Documento, a.EsNie, a.Confirmada))
                    .ToList(),
                dto.Trabajadores
                    .Select(t => new TrabajadorAsignableTec(t.TrabajadorId, $"{t.Nombre} {t.Apellidos}".Trim(), t.Puesto, t.YaAsignado))
                    .ToList(),
                dto.PuedeAsignar);
    }

    public async Task<ResultadoAsignacionTec> AsignarAsync(
        Guid contratoAccesoId, Guid centroId, IReadOnlyList<Guid> trabajadorIds, CancellationToken ct = default)
    {
        // El tope del validador también aquí: el drawer no deja pasar de él, y una tanda mayor no llega al Command.
        if (trabajadorIds.Count is 0 || trabajadorIds.Count > AsignarTrabajadoresContratoAccesoCommandValidator.MaximoPorPeticion)
            return ResultadoAsignacionTec.Error;

        var resultado = await mediator.Send(new AsignarTrabajadoresContratoAccesoCommand(contratoAccesoId, centroId, trabajadorIds), ct);
        if (resultado.EsExitoso)
            return ResultadoAsignacionTec.Hecho;
        return CodigosSinPermiso.Contains(resultado.Error.Codigo) ? ResultadoAsignacionTec.SinPermiso : ResultadoAsignacionTec.Error;
    }
}
