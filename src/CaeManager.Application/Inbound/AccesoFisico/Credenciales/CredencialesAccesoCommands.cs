using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Credenciales;

// Credencial de acceso físico (plan de control de acceso físico, AF-02). Tres comandos del Tenant TCE, todos con
// GestionarInbound y la puerta IAutorizacionInbound como primera orden. No firman ni generan QR (AF-03) ni registran
// entradas (AF-06): solo mueven el estado de la credencial. Su pantalla es PanelCredencialesContrato; regenerar y revocar llevan
// la versión que se vio en ella y, si ya no es la vigente, responden Conflicto sin escribir.
//
// Emitir y regenerar requieren una asignación individual confirmada y vigente, una participación vigente y una evidencia
// Aceptada del mismo Trabajador y Tenant TEC en un contrato de acceso activo y visible para la Asignación de Cartera del actor.
// La credencial es una por Trabajador y Tenant TCE (M8). Lo que no se encuentra o no se ve responde «no encontrado».

[AreaDelEncargo("ContratosAcceso")]
public record EmitirCredencialCommand(Guid TenantOrigenId, Guid TrabajadorOrigenId) : ICommand<Guid>, IComandoInbound;

/// <summary>Invalida la serie anterior de la credencial Emitida: sube la serie y refresca la instantánea del sujeto.</summary>
/// <param name="VersionEsperada">
/// La <see cref="EntidadBase.Version"/> que se vio en el diálogo (<see cref="CredencialResumenDto.Version"/>). Si otra persona
/// regeneró o revocó la credencial mientras tanto, la confirmación respondería por una serie que el actor no vio: es conflicto y
/// no se escribe (<see cref="ConcurrenciaOptimista"/>).
/// </param>
[AreaDelEncargo("ContratosAcceso")]
public record RegenerarCredencialCommand(Guid CredencialId, Guid VersionEsperada) : ICommand<int>, IComandoInbound;

/// <param name="Motivo">Enum cerrado: la credencial no guarda texto libre.</param>
/// <param name="VersionEsperada">La versión que se vio en el diálogo, como en <see cref="RegenerarCredencialCommand"/>.</param>
[AreaDelEncargo("ContratosAcceso")]
public record RevocarCredencialCommand(Guid CredencialId, MotivoRevocacionCredencial Motivo, Guid VersionEsperada)
    : ICommand, IComandoInbound;

public class EmitirCredencialCommandValidator : AbstractValidator<EmitirCredencialCommand>
{
    public EmitirCredencialCommandValidator()
    {
        RuleFor(c => c.TenantOrigenId).NotEmpty();
        RuleFor(c => c.TrabajadorOrigenId).NotEmpty();
    }
}

public class RegenerarCredencialCommandValidator : AbstractValidator<RegenerarCredencialCommand>
{
    public RegenerarCredencialCommandValidator()
    {
        // Guid.Empty desactivaría la comprobación de ConcurrenciaOptimista: la versión vista es obligatoria.
        RuleFor(c => c.VersionEsperada).NotEmpty();
    }
}

public class RevocarCredencialCommandValidator : AbstractValidator<RevocarCredencialCommand>
{
    public RevocarCredencialCommandValidator()
    {
        RuleFor(c => c.Motivo).IsInEnum();
        RuleFor(c => c.VersionEsperada).NotEmpty();
    }
}

public class EmitirCredencialCommandHandler(
    ICredencialAccesoRepository repositorio,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<EmitirCredencialCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(EmitirCredencialCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<Guid>(CredencialAccesoErrores.NoEncontrada);

        var sujeto = await SujetoAcreditable.LocalizarAsync(
            request.TenantOrigenId, request.TrabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, cancellationToken);
        if (sujeto is null)
            return Result.Fallo<Guid>(CredencialAccesoErrores.NoEncontrada);

        if (await repositorio.ObtenerEmitidaDelTrabajadorAsync(request.TenantOrigenId, request.TrabajadorOrigenId, cancellationToken) is not null)
            return Result.Fallo<Guid>(CredencialAccesoErrores.YaEmitida);

        // Un carné perdido se revoca y se emite otro con otra serie (decisiones n.º 12 y 13): la siguiente a la más alta que tuvo.
        var serieAnterior = await repositorio.ObtenerUltimaSerieDelTrabajadorAsync(
            request.TenantOrigenId, request.TrabajadorOrigenId, cancellationToken);
        var credencial = CredencialAcceso.Emitir(sujeto, usuarioId, reloj.GetUtcNow().UtcDateTime, serieAnterior);
        repositorio.Agregar(credencial);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (SujetoAcreditable.EsConflicto(excepcion))
        {
            // Dos emisiones a la vez: el índice único parcial deja pasar una sola.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo<Guid>(CredencialAccesoErrores.YaEmitida);
        }

        return Result.Exito(credencial.Id);
    }
}

public class RegenerarCredencialCommandHandler(
    ICredencialAccesoRepository repositorio,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<RegenerarCredencialCommand, Result<int>>
{
    public async Task<Result<int>> Handle(RegenerarCredencialCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<int>(AutorizacionInboundErrores.SinCapacidad);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<int>(CredencialAccesoErrores.NoEncontrada);

        var credencial = await repositorio.ObtenerPorIdAsync(request.CredencialId, cancellationToken);
        if (credencial is null)
            return Result.Fallo<int>(CredencialAccesoErrores.NoEncontrada);

        // La misma condición que la emisión: regenerar un carné cuyo Trabajador ya no se acredita en un contrato vivo y visible no
        // tiene objeto. De paso trae la instantánea al día (un nombre o un documento corregido en el Tenant TEC).
        var sujeto = await SujetoAcreditable.LocalizarAsync(
            credencial.TenantOrigenId, credencial.TrabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, cancellationToken);
        if (sujeto is null)
            return Result.Fallo<int>(CredencialAccesoErrores.NoEncontrada);
        if (SujetoAcreditable.VersionDistinta(credencial, request.VersionEsperada))
            return Result.Fallo<int>(CredencialAccesoErrores.Conflicto);
        if (credencial.Estado != EstadoCredencialAcceso.Emitida)
            return Result.Fallo<int>(CredencialAccesoErrores.EstadoNoAdmite);

        credencial.Regenerar(sujeto.Nombre, sujeto.DocumentoIdentidad, usuarioId, reloj.GetUtcNow().UtcDateTime);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (SujetoAcreditable.EsConflicto(excepcion))
        {
            // Otro cambio sobre la misma credencial (token de versión): se vuelve a pedir, no se pisa.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo<int>(CredencialAccesoErrores.Conflicto);
        }

        return Result.Exito(credencial.Serie);
    }
}

public class RevocarCredencialCommandHandler(
    ICredencialAccesoRepository repositorio,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<RevocarCredencialCommand, Result>
{
    public async Task<Result> Handle(RevocarCredencialCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(CredencialAccesoErrores.NoEncontrada);

        var credencial = await repositorio.ObtenerPorIdAsync(request.CredencialId, cancellationToken);
        if (credencial is null)
            return Result.Fallo(CredencialAccesoErrores.NoEncontrada);

        // Revocar tiene que poder hacerse también cuando el contrato ya acabó (el carné sigue en el bolsillo del Trabajador):
        // basta con que el actor vea el Trabajador por alguna evidencia, sea cual sea el estado de su contrato.
        if (!await SujetoAcreditable.EsVisibleAsync(
                credencial.TenantOrigenId, credencial.TrabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, cancellationToken))
            return Result.Fallo(CredencialAccesoErrores.NoEncontrada);
        if (SujetoAcreditable.VersionDistinta(credencial, request.VersionEsperada))
            return Result.Fallo(CredencialAccesoErrores.Conflicto);
        if (credencial.Estado != EstadoCredencialAcceso.Emitida)
            return Result.Fallo(CredencialAccesoErrores.EstadoNoAdmite);

        credencial.Revocar(request.Motivo, usuarioId, reloj.GetUtcNow().UtcDateTime);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (SujetoAcreditable.EsConflicto(excepcion))
        {
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(CredencialAccesoErrores.Conflicto);
        }

        return Result.Exito();
    }
}

/// <summary>
/// El sujeto acreditable por asignación individual y evidencias. La instantánea viene de las evidencias del Tenant TCE actual.
/// </summary>
internal static class SujetoAcreditable
{
    private const string ViolacionDeUnicidad = "23505";

    /// <summary>
    /// La instantánea de la evidencia Aceptada más reciente de un contrato de acceso activo y visible con asignación individual
    /// confirmada y vigente para el Trabajador y el Tenant TEC indicados.
    /// </summary>
    public static async Task<CredencialAcceso.Sujeto?> LocalizarAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        var asignaciones = await contratosContext.ListarAsignacionesConfirmadasAsync(
            tenantOrigenId, null, trabajadorOrigenId, cancellationToken);
        var paresAsignados = asignaciones.Where(a => a.TrabajadorId == trabajadorOrigenId)
            .Select(a => (a.ContratoAccesoId, a.CentroId)).ToHashSet();
        if (paresAsignados.Count == 0)
            return null;

        var contratosAsignados = paresAsignados.Select(a => a.ContratoAccesoId).Distinct().ToList();
        var activosAsignados = contratosContext.ContratosAcceso.Where(c => contratosAsignados.Contains(c.Id)
            && c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal == null);
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(activosAsignados, alcanceDatos, cancellationToken);
        var centrosPorContrato = await visibles.Select(c => new { c.Id, c.CentroId }).ToListAsync(cancellationToken);
        var contratoIds = centrosPorContrato.Where(c => paresAsignados.Contains((c.Id, c.CentroId))).Select(c => c.Id).ToList();
        if (contratoIds.Count == 0)
            return null;

        var evidencia = await evidenciasContext.EvidenciasInbound
            // Una evidencia no Aceptada ni acredita ni da el nombre y el documento del carné: la portería los compara con el
            // documento de identidad del visitante, y los de una evidencia rechazada por datos erróneos son los que fallan.
            .Where(EvidenciasInboundProyeccion.AceptadaEnConsulta)
            .Where(e => e.TenantOrigenId == tenantOrigenId && e.TrabajadorOrigenId == trabajadorOrigenId
                        && contratoIds.Contains(e.ContratoAccesoId))
            .OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id)
            .Select(e => new { e.SujetoNombre, e.SujetoDocumentoIdentidad })
            .FirstOrDefaultAsync(cancellationToken);

        return evidencia is null
            ? null
            : new CredencialAcceso.Sujeto(tenantOrigenId, trabajadorOrigenId, evidencia.SujetoNombre, evidencia.SujetoDocumentoIdentidad);
    }

    /// <summary>Hay evidencia del Trabajador en algún contrato (de cualquier estado) que el actor ve.</summary>
    public static async Task<bool> EsVisibleAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        var consulta = contratosContext.ContratosAcceso.Where(c => c.TenantContratistaId == tenantOrigenId);
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(consulta, alcanceDatos, cancellationToken);
        var contratoIds = await visibles.Select(c => c.Id).ToListAsync(cancellationToken);
        return contratoIds.Count > 0
               && await evidenciasContext.EvidenciasInbound.AnyAsync(
                   e => e.TenantOrigenId == tenantOrigenId && e.TrabajadorOrigenId == trabajadorOrigenId
                        && contratoIds.Contains(e.ContratoAccesoId),
                   cancellationToken);
    }

    /// <summary>
    /// La versión que se vio en el diálogo ya no es la vigente (<see cref="ConcurrenciaOptimista"/>). El token de EF solo choca
    /// entre dos escrituras simultáneas: el handler recarga la credencial justo antes de escribir, así que sin esta comparación
    /// una confirmación tardía actuaría sobre una serie que el actor no vio. La versión comparada es la vigente porque
    /// <see cref="ICredencialAccesoRepository.ObtenerPorIdAsync"/> relee la credencial que el circuito ya tuviera rastreada
    /// (<c>ConcurrenciaContexto.ObtenerActualAsync</c>, el patrón de los demás agregados versionados); con la copia de una
    /// lectura anterior el conflicto sería falso y se repetiría. Va después de la visibilidad: una credencial que el actor no
    /// ve responde NoEncontrada aunque la versión sea vieja, sin revelar que existe. <see cref="ConcurrenciaOptimista.Verificar"/> deja
    /// pasar <see cref="Guid.Empty"/> («sin comprobación»); aquí la comprobación no es opcional y el vacío también es conflicto,
    /// aunque el validador ya lo frene.
    /// </summary>
    public static bool VersionDistinta(CredencialAcceso credencial, Guid versionEsperada) =>
        versionEsperada == Guid.Empty
        || ConcurrenciaOptimista.Verificar(credencial, versionEsperada, "la credencial de acceso") is not null;

    // DbException y no PostgresException: Application no depende de Npgsql (FronterasDeCapaTests).
    public static bool EsConflicto(DbUpdateException excepcion) =>
        excepcion is DbUpdateConcurrencyException || excepcion.InnerException is DbException { SqlState: ViolacionDeUnicidad };
}

public static class CredencialAccesoErrores
{
    /// <summary>Una sola respuesta para «no existe» y «no lo ves»: no dice cuál de las dos falla.</summary>
    public static readonly Error NoEncontrada = Error.Crear(
        "CredencialAcceso.NoEncontrada", "No encontramos al Trabajador o su credencial de acceso.");

    public static readonly Error YaEmitida = Error.Crear(
        "CredencialAcceso.YaEmitida", "Este Trabajador ya tiene una credencial de acceso emitida. Regenérala o revócala.");

    public static readonly Error EstadoNoAdmite = Error.Crear(
        "CredencialAcceso.EstadoNoAdmite", "La credencial no está en un estado que admita este cambio.");

    public static readonly Error Conflicto = Error.Crear(
        "CredencialAcceso.Conflicto", "La credencial cambió mientras la modificabas. Vuelve a abrirla e inténtalo de nuevo.");
}
