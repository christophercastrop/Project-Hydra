using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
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
    /// <summary>
    /// El motivo de negocio de cada fallo de los Commands, con su texto en el idioma de la pantalla. Un código que no está
    /// aquí cae al mensaje genérico de la página.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ClavePorCodigo = new Dictionary<string, string>
    {
        [ConsentimientoLecturaErrores.YaDado.Codigo] = "QlYaConcedida",
        [ConsentimientoLecturaErrores.TextoCambiado.Codigo] = "QlTextoCambiado",
        [ConsentimientoLecturaErrores.LecturaYaRevocada.Codigo] = "QlErrorYaRevocada",
        [ConsentimientoLecturaErrores.SinRevocacion.Codigo] = "QlErrorSinRevocacion",
        [ConsentimientoLecturaErrores.DecisionCambiada.Codigo] = "QlErrorDecisionCambiada",
        [ConsentimientoLecturaErrores.SinConsentimiento.Codigo] = "QlErrorSinConsentimiento",
        [ConsentimientoLecturaErrores.SinContratoVinculado.Codigo] = "QlErrorSinContrato",
        [AutorizacionLecturaAutoridad.SoloAdministrador.Codigo] = "QlErrorSinPermiso",
        // B9-2: el Administrador que opera la organización desde otra (Operador CAE externo, encargo) no la decide.
        [AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo] = "QlErrorSinCuentaPropia",
    };

    public bool Disponible => true;

    /// <summary>El registro de lecturas por Tenant TCE todavía no tiene Query: la pantalla lo dice en vez de enseñar una lista vacía.</summary>
    public bool RegistroDisponible => false;

    public async Task<PanoramaLecturaTec?> ObtenerAsync(CancellationToken ct = default)
    {
        var panorama = await mediator.Send(new ObtenerQuienLeeQuery(), ct);
        if (panorama is null)
            return null;

        var consentimiento = panorama.Consentimiento;
        var autorizacion = new AutorizacionUnicaTec(
            consentimiento is not null,
            consentimiento is null ? null : DateOnly.FromDateTime(APeninsular(consentimiento.OtorgadoEnUtc)),
            consentimiento?.OtorgadoPor,
            consentimiento?.ConsentimientoId,
            consentimiento?.OtorgadoEnUtc);

        // Se desempata por las fechas que se ven (día peninsular), sin depender del orden de llegada ni mostrar ids.
        var sinNombre = panorama.TenantsTce.Where(t => t.Nombre is null)
            .GroupBy(t => RotuloSinNombre(t, autorizacion.Fecha))
            .SelectMany(grupo => grupo.OrderBy(t => t.TenantTceId).Select((t, indice) => new
            {
                t.TenantTceId,
                Rotulo = grupo.Count() == 1 ? grupo.Key : textos["QlLecturaOrdinal", grupo.Key, indice + 1].Value,
            }))
            .ToDictionary(t => t.TenantTceId, t => t.Rotulo);
        var clientes = panorama.TenantsTce
            .Select(t => new LecturaClienteTec(
                t.TenantTceId,
                t.Nombre ?? sinNombre[t.TenantTceId],
                t.Contratos.Count(c => c.EnVigor),
                t.Contratos.Where(c => c.EnVigor && c.CentroNombre is not null)
                    .Select(c => c.CentroNombre!).Distinct().ToList(),
                t.TrabajadoresAsignados,
                // Sin vehículos en la lectura Inbound: no se lee ningún documento de vehículo.
                0,
                t.UltimaLecturaUtc is { } ultima ? new DateTimeOffset(APeninsular(ultima), TimeSpan.Zero) : null,
                t.RevocadaEnUtc is { } revocada ? DateOnly.FromDateTime(APeninsular(revocada)) : null,
                Traducir(t.Estado),
                t.RevocacionId))
            .ToList();

        return new PanoramaLecturaTec(autorizacion, clientes, panorama.TieneCuentaPropiaAdministradora,
            panorama.Autorizante, panorama.DatosEmpresaIncompletos);
    }

    /// <summary>No se llama mientras <see cref="RegistroDisponible"/> sea false: una lista vacía afirmaría que nadie leyó nada.</summary>
    public Task<IReadOnlyList<RegistroLecturaTec>> RegistroAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        throw new NotSupportedException("El registro de lecturas todavía no tiene Query: RegistroDisponible es false.");

    private string RotuloSinNombre(TenantTceQuienLeeDto t, DateOnly? autorizacion)
    {
        var partes = new List<string> { textos["QlClienteSinNombre"].Value };
        if (autorizacion is { } fecha)
            partes.Add(textos["QlAutorizacionEl", PresentacionTenantTec.Fecha(fecha)].Value);
        if (t.ConfirmadaEnUtc is { } confirmada)
            partes.Add(textos["QlConfirmadoEl", PresentacionTenantTec.Fecha(DateOnly.FromDateTime(APeninsular(confirmada)))].Value);
        if (t.RevocadaEnUtc is { } revocada)
            partes.Add(textos["QlRevocadoEl", PresentacionTenantTec.Fecha(DateOnly.FromDateTime(APeninsular(revocada)))].Value);
        return string.Join(" · ", partes);
    }

    public async Task<RespuestaAccionTec> ConcederAutorizacionUnicaAsync(
        string versionMostrada, EmpresaAutorizanteTec autorizanteMostrada, CancellationToken ct = default)
    {
        var resultado = await mediator.Send(new DarConsentimientoLecturaCommand(versionMostrada, autorizanteMostrada), ct);
        if (resultado.EsFallido && resultado.Error.Codigo == ConsentimientoLecturaErrores.NoDisponible.Codigo)
            return ResultadoAccionTec.NoDisponible;

        return Traducir(resultado);
    }

    /// <param name="clienteEmpresarialId">El <c>TenantTceId</c> (deuda terminológica: ver la clase).</param>
    /// <param name="revocacionId">La revocación que mostraba el panorama: si ya no es la vigente, el Command no cierra nada.</param>
    public async Task<RespuestaAccionTec> AutorizarAsync(Guid clienteEmpresarialId, Guid revocacionId, CancellationToken ct = default) =>
        Traducir(await mediator.Send(new RestablecerLecturaTenantTceCommand(clienteEmpresarialId, revocacionId), ct));

    /// <param name="clienteEmpresarialId">El <c>TenantTceId</c> (deuda terminológica: ver la clase).</param>
    public async Task<RespuestaAccionTec> RevocarAsync(Guid clienteEmpresarialId, CancellationToken ct = default) =>
        Traducir(await mediator.Send(new RevocarLecturaTenantTceCommand(clienteEmpresarialId), ct));

    public async Task<RespuestaAccionTec> RevocarAutorizacionUnicaAsync(Guid consentimientoId, CancellationToken ct = default) =>
        Traducir(await mediator.Send(new RevocarConsentimientoLecturaCommand(consentimientoId), ct));

    private RespuestaAccionTec Traducir(Result resultado)
    {
        if (resultado.EsExitoso)
            return ResultadoAccionTec.Hecho;

        return new RespuestaAccionTec(
            ResultadoAccionTec.Error,
            ClavePorCodigo.TryGetValue(resultado.Error.Codigo, out var clave) ? textos[clave].Value : null);
    }

    private static EstadoLecturaClienteTec Traducir(EstadoLecturaTenantTce estado) => estado switch
    {
        EstadoLecturaTenantTce.Lee => EstadoLecturaClienteTec.Lee,
        EstadoLecturaTenantTce.RevocadaPorTi => EstadoLecturaClienteTec.RevocadaPorTi,
        EstadoLecturaTenantTce.SinConfirmar => EstadoLecturaClienteTec.SinConfirmar,
        EstadoLecturaTenantTce.Rechazado => EstadoLecturaClienteTec.Rechazado,
        EstadoLecturaTenantTce.SinContratoEnVigor => EstadoLecturaClienteTec.SinContratoEnVigor,
        EstadoLecturaTenantTce.SinConsentimiento => EstadoLecturaClienteTec.SinAutorizacion,
        _ => throw new ArgumentOutOfRangeException(nameof(estado), estado, "Estado de lectura sin traducir."),
    };

    private static DateTime APeninsular(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).EnHoraPeninsular();
}
