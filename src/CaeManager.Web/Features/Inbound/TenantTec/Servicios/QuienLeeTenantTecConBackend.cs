using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// «Quién lee mis documentos» con datos reales (B-09b, PR 1): el consentimiento único del Tenant TEC, la lectura por Tenant
/// TCE, su revocación y su restablecimiento, por <see cref="ObtenerQuienLeeQuery"/> y los Commands de
/// <c>Application.Inbound.ConsentimientoLectura</c>. La autoridad la deciden los handlers (Administrador del Tenant TEC,
/// después de la capacidad ParticipanteTec); aquí solo se traduce.
/// </summary>
/// <remarks>
/// Deuda terminológica: <see cref="IQuienLeeTenantTec"/> y <see cref="LecturaClienteTec"/> llaman
/// <c>ClienteEmpresarialId</c> al lector, pero el esquema y los Commands lo identifican por el Tenant TCE. Aquí ese
/// parámetro lleva siempre el <c>TenantTceId</c>; renombrarlo es un incremento propio.
/// </remarks>
public sealed class QuienLeeTenantTecConBackend(IMediator mediator, IStringLocalizer<TextosInboundTenantTec> textos) : IQuienLeeTenantTec
{
    private const string EstadoActivo = "Activo";

    public bool Disponible => true;

    public async Task<PanoramaLecturaTec?> ObtenerAsync(CancellationToken ct = default)
    {
        var panorama = await mediator.Send(new ObtenerQuienLeeQuery(), ct);
        if (panorama is null)
            return null;

        var consentimiento = panorama.Consentimiento;
        var autorizacion = new AutorizacionUnicaTec(
            consentimiento is not null,
            consentimiento is null ? null : DateOnly.FromDateTime(APeninsular(consentimiento.OtorgadoEnUtc)),
            consentimiento?.OtorgadoPor);

        var clientes = panorama.TenantsTce
            .Select(t => new LecturaClienteTec(
                t.TenantTceId,
                t.Nombre ?? textos["QlClienteSinNombre"].Value,
                t.Contratos.Count(c => c.Estado == EstadoActivo),
                t.Contratos.Where(c => c.Estado == EstadoActivo && c.CentroNombre is not null)
                    .Select(c => c.CentroNombre!).Distinct().ToList(),
                t.TrabajadoresAsignados,
                // Sin vehículos en la lectura Inbound: no se lee ningún documento de vehículo.
                0,
                t.UltimaLecturaUtc is { } ultima ? new DateTimeOffset(APeninsular(ultima), TimeSpan.Zero) : null,
                t.RevocadaEnUtc is { } revocada ? DateOnly.FromDateTime(APeninsular(revocada)) : null))
            .ToList();

        return new PanoramaLecturaTec(autorizacion, clientes);
    }

    // shortcut: el registro de lecturas por Tenant TCE sigue sin backend (la traza existe en el Tenant TEC, pero nombrar el
    // Documento y de quién es pide su propia Query); cablearlo cuando entre la Query del registro.
    public Task<IReadOnlyList<RegistroLecturaTec>> RegistroAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RegistroLecturaTec>>([]);

    /// <summary>
    /// Dar el consentimiento desde esta pantalla no está publicado: el plan (B9-1) exige el texto legal versionado y
    /// aprobado, y lo conecta B-09c. Hasta entonces responde «no disponible», como el sustituto sin backend, y no envía
    /// ningún Command: un consentimiento creado aquí sería real y no caduca.
    /// </summary>
    public Task<ResultadoAccionTec> ConcederAutorizacionUnicaAsync(CancellationToken ct = default) =>
        Task.FromResult(ResultadoAccionTec.NoDisponible);

    /// <param name="clienteEmpresarialId">El <c>TenantTceId</c> (deuda terminológica: ver la clase).</param>
    public async Task<ResultadoAccionTec> AutorizarAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        Traducir((await mediator.Send(new RestablecerLecturaTenantTceCommand(clienteEmpresarialId), ct)).EsExitoso);

    /// <param name="clienteEmpresarialId">El <c>TenantTceId</c> (deuda terminológica: ver la clase).</param>
    public async Task<ResultadoAccionTec> RevocarAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        Traducir((await mediator.Send(new RevocarLecturaTenantTceCommand(clienteEmpresarialId), ct)).EsExitoso);

    private static ResultadoAccionTec Traducir(bool exito) => exito ? ResultadoAccionTec.Hecho : ResultadoAccionTec.Error;

    private static DateTime APeninsular(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).EnHoraPeninsular();
}
