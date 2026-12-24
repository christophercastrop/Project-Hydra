using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;

/// <summary>
/// El carné de un Trabajador del Tenant TEC para un Tenant TCE (tarjeta 40): uno por Trabajador y Tenant TCE, nunca
/// compartido entre Tenants TCE. <see cref="Tokens"/> son los QR firmados (uno, o uno por Centro si no caben, D-8) y solo
/// llegan con <see cref="Disponible"/> si se pidió la firma. Un carné no disponible no dice por qué. <see cref="FechaDatosUtc"/>
/// es la fecha de los datos (D-2). <see cref="ValidoHasta"/> es la fecha máxima de los QR, incluso al listar sin firmar.
/// El documento de identidad del Trabajador no sale de esta consulta, ni entero ni en parte.
/// </summary>
public sealed record CarneTecDto(
    Guid CredencialId,
    Guid TenantTceId,
    string ClienteNombre,
    Guid TrabajadorId,
    string TrabajadorNombre,
    string? Puesto,
    string EmpresaNombre,
    IReadOnlyList<CentroCarneTecDto> Centros,
    bool Disponible,
    DateTime FechaDatosUtc,
    IReadOnlyList<string> Tokens,
    ColorCarne Color = ColorCarne.Azul)
{
    public DateOnly? ValidoHasta => Centros.Max(c => c.ValidoHastaQr);
}

/// <summary>El fin de acceso según los contratos vigentes del Centro y el último día firmado para ese Centro en el QR.</summary>
public sealed record CentroCarneTecDto(string Nombre, DateOnly? FinAcceso, DateOnly? ValidoHastaQr);

/// <summary>
/// Los carnés de los Trabajadores del Tenant TEC activo, uno por Tenant TCE (AF-04). Las credenciales salen de la lectura entre
/// Tenants <see cref="ILectorCredencialesTec"/> (gate D10, solo origen el Tenant TEC, P-4); el nombre, el puesto y la Empresa
/// salen del propio Trabajador del Tenant TEC, no de la instantánea del Tenant TCE. Un Trabajador eliminado o anonimizado no da
/// carné. El lector solo da serie si el documento de la ficha coincide con el de la credencial emitida.
/// Firmar es aquí: la clave privada vive en la aplicación (AF-03).
///
/// <para>
/// Fecha máxima que se firma: el último día del contrato en ese Centro, con un máximo de un año contando el día de la descarga;
/// un contrato sin fecha de fin lleva ese máximo (DECISION_LOG 2026-12-24, punto 1). La fecha no autoriza la entrada: la
/// portería recalcula el veredicto en el servidor en cada lectura (P-3), así que revocar o regenerar la credencial, cerrar o
/// acortar el contrato, retirar la participación o la asignación, dar de baja el Centro o corregir el documento de identidad
/// cortan en la lectura siguiente, no en esta fecha.
/// </para>
///
/// <para>
/// Esa vigencia larga vale solo con conexión. Un lector sin conexión, que hoy no existe, no puede fiarse solo de la fecha del
/// código: la misma decisión le deja la regla estricta (hoy y mañana), que tendría que traer con su propia instantánea.
/// </para>
///
/// <para>
/// Solo para quien tiene la capacidad ParticipanteTec y es Administrador del Tenant TEC, como
/// <c>ObtenerRequerimientosTecQuery</c>: su alcance de datos es el Tenant entero, así que no recorta por cartera. Para el
/// resto, lista vacía salvo que la pantalla pida distinguir la denegación. La descarga siempre pide la firma.
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerCarnesTecQuery(bool FirmarQr = true, bool AvisarSinPermiso = false) : IRequest<IReadOnlyList<CarneTecDto>>;

public class ObtenerCarnesTecQueryHandler(
    ILectorCredencialesTec lector,
    IFirmanteCredencialAcceso firmante,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual)
    : IRequestHandler<ObtenerCarnesTecQuery, IReadOnlyList<CarneTecDto>>
{
    /// <summary>
    /// Máximo de vigencia del código, en años, contando el día de la descarga (DECISION_LOG 2026-12-24, punto 1).
    /// </summary>
    /// <remarks>
    /// Límite: el gate D10 de app_inbound_tec_credenciales() exige que el contrato ya haya empezado, así que el carné de un
    /// contrato que empieza mañana no se puede descargar hoy (D-2, sin confirmar).
    /// </remarks>
    public const int VigenciaMaximaAnios = 1;

    public async Task<IReadOnlyList<CarneTecDto>> Handle(ObtenerCarnesTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
            || tenantActual.TenantId is not { } tenant || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuario)
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];

        var hoy = DiaDeNegocio.Hoy();
        var filas = await lector.CredencialesAsync(cancellationToken);
        if (filas.Count == 0 || filas.Any(f => DiaDeNegocio.De(f.FechaDatosUtc) != hoy))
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

        // Durante las lecturas locales pueden retirar la asignación, cerrar un Centro o revocar la serie.
        // Se compara cada carné completo sin depender del orden de SQL ni de la hora de consulta.
        if (!await PermitidoAsync(tenant, usuario, cancellationToken))
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];
        var actuales = (await lector.CredencialesAsync(cancellationToken)).ToLookup(f => f.CredencialId);
        if (!await PermitidoAsync(tenant, usuario, cancellationToken))
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];
        if (DiaDeNegocio.Hoy() != hoy || actuales.Any(grupo => grupo.Any(f => DiaDeNegocio.De(f.FechaDatosUtc) != hoy)))
            return [];

        // Solo la descarga dibuja la tarjeta.
        var colores = request.FirmarQr ? await lector.ColoresAsync(cancellationToken) : new Dictionary<Guid, ColorCarne>();
        // El día de la descarga ya cuenta: un año justo acaba la víspera.
        var tope = hoy.AddYears(VigenciaMaximaAnios).AddDays(-1);
        var carnes = new List<CarneTecDto>();
        foreach (var previa in filas.GroupBy(f => f.CredencialId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var credencial = actuales[previa.Key].ToList();
            if (credencial.Count != previa.Count() || !SinInstante(previa).SequenceEqual(SinInstante(credencial)))
                continue;

            var primera = credencial.First();
            if (!trabajadores.TryGetValue(primera.TrabajadorOrigenId, out var trabajador)
                || credencial.Select(f => f.CentroId).Distinct().Count() != credencial.Count
                || credencial.Any(f => f.TrabajadorOrigenId != primera.TrabajadorOrigenId || f.TenantTceId != primera.TenantTceId
                    || f.Disponible != primera.Disponible || f.Serie != primera.Serie
                    || (f.Disponible && (f.Serie is null || f.VigenteHasta < hoy))))
                continue;

            var centros = credencial.Select(f => new
            {
                f.CentroId,
                f.CentroNombre,
                FinAcceso = f.VigenteHasta,
                ValidoHastaQr = f.VigenteHasta is { } hasta && hasta < tope ? hasta : tope,
            })
                .ToList();
            var tokens = primera.Disponible && request.FirmarQr
                ? firmante.Firmar(new CredencialParaFirmar(primera.CredencialId, primera.Serie!.Value,
                    centros.Select(c => new CentroConFechaMaxima(c.CentroId, c.ValidoHastaQr)).ToList()))
                : [];

            carnes.Add(new CarneTecDto(
                primera.CredencialId, primera.TenantTceId, primera.TenantTceNombre, trabajador.Id,
                $"{trabajador.Nombre} {trabajador.Apellidos}".Trim(), trabajador.Puesto,
                trabajador.EmpresaId is { } empresaId ? empresas.GetValueOrDefault(empresaId) ?? string.Empty : string.Empty,
                centros.Select(c => new CentroCarneTecDto(c.CentroNombre,
                    primera.Disponible ? c.FinAcceso : null,
                    primera.Disponible ? c.ValidoHastaQr : null)).ToList(),
                primera.Disponible,
                primera.FechaDatosUtc,
                tokens,
                colores.GetValueOrDefault(primera.CredencialId)));
        }

        if (!await PermitidoAsync(tenant, usuario, cancellationToken))
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];
        return DiaDeNegocio.Hoy() == hoy ? carnes : [];

        static IEnumerable<CredencialTecDto> SinInstante(IEnumerable<CredencialTecDto> datos) =>
            datos.OrderBy(f => f.CentroId).Select(f => f with { FechaDatosUtc = default });
    }

    private async Task<bool> PermitidoAsync(Guid tenant, Guid usuario, CancellationToken ct) =>
        await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
        && await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService)
        && await currentUserService.ObtenerUsuarioActualIdAsync() == usuario
        && tenantActual.TenantId == tenant;
}
