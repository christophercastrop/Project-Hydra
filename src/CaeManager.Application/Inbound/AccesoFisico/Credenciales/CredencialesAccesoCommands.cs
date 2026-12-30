using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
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
// Para regenerar tienen que ser visibles todos los contratos de acceso que sostienen la credencial. Tras la baja lógica de su
// Centro, un contrato ya no basta para emitir ni regenerar (A-4); la baja se comprueba también bajo bloqueo.
// Revocar exige un contrato de esa cartera que sostenga la credencial o, si ya no la sostiene ninguno del Tenant TCE, uno de esa
// cartera con una evidencia Aceptada del Trabajador (SujetoAcreditable.AccionesAsync, hallazgo R4-01).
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
    : ICommand, IComandoInbound
{
    /// <summary>Contrato del cierre. Si se omite al revocar por fin de la relación, se busca uno finalizado y visible.</summary>
    public Guid? ContratoFinalizadoId { get; init; }
}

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
        When(c => c.ContratoFinalizadoId.HasValue, () =>
        {
            RuleFor(c => c.ContratoFinalizadoId).NotEqual(Guid.Empty);
            RuleFor(c => c.Motivo).Equal(MotivoRevocacionCredencial.FinDeLaRelacion);
        });
        RuleFor(c => c.VersionEsperada).NotEmpty();
    }
}

public class EmitirCredencialCommandHandler(
    ICredencialAccesoRepository repositorio,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IAlcanceDatosService alcanceDatos,
    IInvalidadorAlcance invalidadorAlcance,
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

        var candidatas = await SujetoAcreditable.LocalizarAsync(
            request.TenantOrigenId, request.TrabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance,
            paraRegenerar: false, cancellationToken);
        return await SujetoAcreditable.ConDocumentoActualAsync(candidatas, repositorio, alcanceDatos, invalidadorAlcance,
            (sujeto, _, ct) => EmitirAsync(request, sujeto, usuarioId, ct), cancellationToken);
    }

    private async Task<Result<Guid>> EmitirAsync(
        EmitirCredencialCommand request, SujetoAcreditable.Acreditacion acreditacion, Guid usuarioId, CancellationToken cancellationToken)
    {
        if (await repositorio.ObtenerEmitidaDelTrabajadorAsync(request.TenantOrigenId, request.TrabajadorOrigenId, cancellationToken) is not null)
            return Result.Fallo<Guid>(CredencialAccesoErrores.YaEmitida);
        if (await acreditacion.ErrorDeDocumentoAsync(contratosContext, cancellationToken) is { } error)
            return Result.Fallo<Guid>(error);

        // Un carné perdido se revoca y se emite otro con otra serie (decisiones n.º 12 y 13): la siguiente a la más alta que tuvo.
        var serieAnterior = await repositorio.ObtenerUltimaSerieDelTrabajadorAsync(
            request.TenantOrigenId, request.TrabajadorOrigenId, cancellationToken);
        var credencial = CredencialAcceso.Emitir(acreditacion.Datos, usuarioId, reloj.GetUtcNow().UtcDateTime, serieAnterior);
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
    IInvalidadorAlcance invalidadorAlcance,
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

        // A-3. La nueva serie invalida el carné en todos los contratos que lo sostienen.
        var candidatas = await SujetoAcreditable.LocalizarAsync(
            credencial.TenantOrigenId, credencial.TrabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance,
            paraRegenerar: true, cancellationToken);
        return await SujetoAcreditable.ConDocumentoActualAsync(candidatas, repositorio, alcanceDatos, invalidadorAlcance,
            (sujeto, otros, ct) => RegenerarAsync(request, sujeto, otros, usuarioId, ct), cancellationToken);
    }

    private async Task<Result<int>> RegenerarAsync(
        RegenerarCredencialCommand request, SujetoAcreditable.Acreditacion acreditacion, IReadOnlyCollection<Guid> otrosContratosAsignados,
        Guid usuarioId, CancellationToken cancellationToken)
    {
        var sujeto = acreditacion.Datos;
        // Tras la espera puede haber cambiado la cartera o haberse confirmado otra asignación. El contrato de la
        // instantánea ya se comprobó bajo bloqueo. Los demás llegan leídos con los contratos del Trabajador bloqueados
        // (ConVigenciaBloqueadaAsync), así que en ellos no se confirma otra asignación hasta el COMMIT (residuo declarado en
        // BloqueoContratosAcceso.TomarDelCarneAsync). Comprobar evidencia y visibilidad en una sola consulta.
        if (otrosContratosAsignados.Count > 0)
        {
            var conAceptada = SujetoAcreditable.EvidenciasAceptadasDelTrabajador(
                evidenciasContext, sujeto.TenantOrigenId, sujeto.TrabajadorOrigenId)
                .Select(e => e.ContratoAccesoId);
            var otros = contratosContext.ContratosAcceso.Where(c => otrosContratosAsignados.Contains(c.Id)
                && c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal == null && conAceptada.Contains(c.Id));
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(otros, alcanceDatos, cancellationToken);
            if (await otros.Select(c => c.Id).Except(visibles.Select(c => c.Id)).AnyAsync(cancellationToken))
                return Result.Fallo<int>(CredencialAccesoErrores.NoEncontrada);
        }

        // Tras la espera y en cada reintento, con seguimiento en la transacción que guarda.
        var credencial = await repositorio.ObtenerPorIdAsync(request.CredencialId, cancellationToken);
        if (credencial is null)
            return Result.Fallo<int>(CredencialAccesoErrores.NoEncontrada);
        if (SujetoAcreditable.VersionDistinta(credencial, request.VersionEsperada))
            return Result.Fallo<int>(CredencialAccesoErrores.Conflicto);
        if (credencial.Estado != EstadoCredencialAcceso.Emitida)
            return Result.Fallo<int>(CredencialAccesoErrores.EstadoNoAdmite);
        if (await acreditacion.ErrorDeDocumentoAsync(contratosContext, cancellationToken) is { } error)
            return Result.Fallo<int>(error);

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
    IInvalidadorAlcance invalidadorAlcance,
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

        // Revocar exige tener en la Asignación de Cartera un contrato de acceso que sostiene la credencial (R4-01): no basta
        // con ver al Trabajador por cualquier evidencia. La regla, en SujetoAcreditable.AccionesAsync.
        var acciones = await SujetoAcreditable.AccionesAsync(
            credencial.TenantOrigenId, credencial.TrabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance, cancellationToken);
        if (!acciones.Revocar)
            return Result.Fallo(CredencialAccesoErrores.NoEncontrada);
        if (request.ContratoFinalizadoId.HasValue && request.Motivo != MotivoRevocacionCredencial.FinDeLaRelacion)
            return Result.Fallo(CredencialAccesoErrores.NoEncontrada);

        if (request.Motivo == MotivoRevocacionCredencial.FinDeLaRelacion)
        {
            var contratoId = request.ContratoFinalizadoId ?? acciones.FinalizadosVisibles.FirstOrDefault();
            if (!acciones.PermiteRevisarFin(contratoId))
                return Result.Fallo(CredencialAccesoErrores.NoEncontrada);

            var diaAlEmpezar = DiaDeNegocio.Hoy();
            return await repositorio.ConVigenciaBloqueadaAsync<bool>(
                contratoId, credencial.TenantOrigenId, credencial.TrabajadorOrigenId, incluirTodosLosDelTenantTec: true,
                async (vigente, otros, ct) =>
                {
                    invalidadorAlcance.Invalidar();
                    if (vigente is not null || otros.Count != 0
                        || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                        || await currentUser.ObtenerUsuarioActualIdAsync() != usuarioId
                        || !await SujetoAcreditable.PermiteFinTrasBloqueoAsync(contratoId, credencial, contratosContext,
                            evidenciasContext, alcanceDatos, invalidadorAlcance, ct))
                        return Result.Fallo<bool>(CredencialAccesoErrores.NoEncontrada);

                    // Las comprobaciones mezclan el día de la base (asignaciones) y el de la aplicación (contratos). Si no es
                    // el mismo de principio a fin, por la medianoche o por un desfase de relojes, un contrato que empieza el
                    // día nuevo podría quedar fuera: se vuelve a pedir.
                    var diaDeLaBase = await repositorio.DiaDeLaTransaccionAsync(ct);
                    if (diaAlEmpezar != diaDeLaBase || DiaDeNegocio.Hoy() != diaDeLaBase)
                        return Result.Fallo<bool>(CredencialAccesoErrores.Conflicto);

                    var actual = await repositorio.ObtenerPorIdAsync(request.CredencialId, ct);
                    if (actual is null)
                        return Result.Fallo<bool>(CredencialAccesoErrores.NoEncontrada);
                    var resultado = await GuardarAsync(actual, request, usuarioId, ct);
                    return resultado.EsExitoso ? Result.Exito(true) : Result.Fallo<bool>(resultado.Error);
                }, cancellationToken);
        }

        return await GuardarAsync(credencial, request, usuarioId, cancellationToken);
    }

    private async Task<Result> GuardarAsync(CredencialAcceso credencial, RevocarCredencialCommand request,
        Guid usuarioId, CancellationToken cancellationToken)
    {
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

    // El vínculo del carné con un contrato requiere una evidencia aceptada del Trabajador.
    // La aptitud para entrar se evalúa aparte con las cadenas de correcciones completas.
    internal static IQueryable<EvidenciaInbound> EvidenciasAceptadasDelTrabajador(
        IEvidenciasInboundQueryContext contexto, Guid tenantOrigenId, Guid trabajadorOrigenId) =>
        contexto.EvidenciasInbound.Where(EvidenciasInboundProyeccion.AceptadaEnConsulta)
            .Where(e => e.TenantOrigenId == tenantOrigenId && e.TrabajadorOrigenId == trabajadorOrigenId);

    /// <summary>
    /// La instantánea de una evidencia Aceptada de un contrato de acceso activo y visible con asignación individual
    /// confirmada y vigente para el Trabajador y el Tenant TEC indicados. Todo en una misma instantánea de lectura (ver la
    /// sobrecarga por lotes de <c>AccionesAsync</c>).
    /// </summary>
    internal sealed record Acreditacion(Guid ContratoId, Guid EvidenciaId, CredencialAcceso.Sujeto Datos)
    {
        public async Task<Error?> ErrorDeDocumentoAsync(IContratosAccesoQueryContext contexto, CancellationToken cancellationToken)
        {
            var cotejo = await contexto.ListarAsignacionesConfirmadasAsync(
                Datos.TenantOrigenId, null, Datos.TrabajadorOrigenId, cancellationToken, evidenciaParaEmitir: EvidenciaId);
            var asignacion = cotejo.SingleOrDefault(a => a.ContratoAccesoId == ContratoId);
            if (asignacion is null)
                return CredencialAccesoErrores.NoEncontrada;
            return asignacion.FaltaValidarDocumento ? CredencialAccesoErrores.FaltaValidarDocumento : null;
        }

        public Task<Result<T>> ConVigenciaBloqueadaAsync<T>(
            ICredencialAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IInvalidadorAlcance invalidadorAlcance,
            Func<IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> guardar, CancellationToken cancellationToken) =>
            repositorio.ConVigenciaBloqueadaAsync<T>(ContratoId, Datos.TenantOrigenId, Datos.TrabajadorOrigenId, incluirTodosLosDelTenantTec: false,
                async (clienteEmpresarialId, otros, ct) =>
                {
                    invalidadorAlcance.Invalidar();
                    if (clienteEmpresarialId is not { } id || !await ContratoAccesoAutorizacion.VisibleAsync(id, alcanceDatos, ct))
                        return Result.Fallo<T>(CredencialAccesoErrores.NoEncontrada);

                    return await guardar(otros, ct);
                }, cancellationToken);
    }

    // El cotejo solo devuelve indicadores. Se prueba el documento de cada candidata en orden de validación,
    // con el bloqueo y las comprobaciones de su propio contrato. Solo una discrepancia permite probar el
    // siguiente documento. Un rechazo posterior a la foto, una baja o un conflicto detienen la operación.
    public static async Task<Result<T>> ConDocumentoActualAsync<T>(
        IReadOnlyList<Acreditacion> candidatas, ICredencialAccesoRepository repositorio,
        IAlcanceDatosService alcanceDatos, IInvalidadorAlcance invalidadorAlcance,
        Func<Acreditacion, IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> guardar, CancellationToken cancellationToken)
    {
        foreach (var candidata in candidatas.DistinctBy(c => ValidadorIdentificacion.Normalizar(c.Datos.DocumentoIdentidad)))
        {
            var resultado = await candidata.ConVigenciaBloqueadaAsync(repositorio, alcanceDatos, invalidadorAlcance,
                (otros, ct) => guardar(candidata, otros, ct), cancellationToken);
            if (resultado.EsExitoso || !resultado.Error.Equals(CredencialAccesoErrores.FaltaValidarDocumento))
                return resultado;
        }

        return Result.Fallo<T>(candidatas.Count == 0 ? CredencialAccesoErrores.NoEncontrada : CredencialAccesoErrores.FaltaValidarDocumento);
    }

    public static Task<IReadOnlyList<Acreditacion>> LocalizarAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IAlcanceDatosService alcanceDatos, IInvalidadorAlcance invalidadorAlcance,
        bool paraRegenerar, CancellationToken cancellationToken) =>
        contratosContext.EnInstantaneaDeLecturaAsync(
            ct => LocalizarEnLaFotoAsync(tenantOrigenId, trabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance, paraRegenerar, ct),
            cancellationToken);

    private static async Task<IReadOnlyList<Acreditacion>> LocalizarEnLaFotoAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IAlcanceDatosService alcanceDatos, IInvalidadorAlcance invalidadorAlcance,
        bool paraRegenerar, CancellationToken cancellationToken)
    {
        var acciones = await AccionesAsync(
            tenantOrigenId, trabajadorOrigenId, contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance, cancellationToken);
        if (paraRegenerar ? !acciones.Regenerar : !acciones.Emitir)
            return [];

        var contratoIds = acciones.SostenedoresEnLaCartera;
        var candidatas = EvidenciasAceptadasDelTrabajador(evidenciasContext, tenantOrigenId, trabajadorOrigenId)
            .Where(e => contratoIds.Contains(e.ContratoAccesoId));
        // El cotejo de emisión descarta las pendientes. Antes de elegir una por documento de
        // identidad, evita que una pendiente oculte otra válida del mismo Trabajador.
        if (evidenciasContext.PendientesDeIdentidad is { } pendientes)
            candidatas = candidatas.Where(e => !pendientes.Contains(e.Id));
        return await candidatas.OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id)
            .Select(e => new Acreditacion(e.ContratoAccesoId, e.Id,
                new CredencialAcceso.Sujeto(tenantOrigenId, trabajadorOrigenId, e.SujetoNombre, e.SujetoDocumentoIdentidad)))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Lo que el actor puede hacer con la credencial de un Trabajador según los contratos de acceso que la sostienen (hallazgo
    /// R4-01 de la auditoría multi-Tenant de Inbound del 2026-12-10). La credencial es una por Trabajador y Tenant TCE (M8) y vale
    /// en todos los Centros (decisión n.º 6), así que regenerarla o revocarla afecta a todos los contratos que la sostienen, también
    /// a los de otra Asignación de Cartera.
    ///
    /// <list type="bullet">
    /// <item><b>Contrato que la sostiene.</b> El de la condición de la emisión, mirado en todo el Tenant TCE y sin recortar por la
    /// cartera: contrato de acceso Activo y sin cierre real, con una asignación individual confirmada y vigente del Trabajador a
    /// su Centro y una evidencia Aceptada suya en él. La credencial no guarda el contrato desde el que se emitió (sin columna).</item>
    /// <item><b>Regenerar</b> exige al menos un contrato que la sostenga y que todos sean visibles. Para emitir basta uno.</item>
    /// <item><b>Centro dado de baja (A-4).</b> Para emitir y regenerar solo cuentan los contratos que la sostienen con su Centro
    /// vigente: al menos uno, y de la cartera para emitir. Un contrato de un Centro dado de baja sigue contando como sostenedor
    /// para revocar y para exigir alcance sobre todos al regenerar.</item>
    /// <item><b>Revocar</b>, si algún contrato la sostiene: basta uno visible. Ver al Trabajador por otro contrato (con una
    /// evidencia en cualquier estado, o Aceptada en un contrato ya cerrado) no basta: la revocación cortaría el acceso que sostiene
    /// otra cartera.</item>
    /// <item><b>Revocar</b>, si ninguno la sostiene ya (contrato acabado, asignación retirada): un contrato de la cartera, en
    /// cualquier estado, con una evidencia Aceptada del Trabajador, es decir, uno que pudo sostenerla. El carné sigue en el
    /// bolsillo del Trabajador cuando el contrato acaba y tiene que poder revocarse.</item>
    /// </list>
    ///
    /// <para>
    /// La comprobación mira contratos fuera de la cartera del actor solo para saber si existen; no devuelve cuáles. Que la
    /// respuesta cambie revela un bit (hay otra cartera que sostiene la credencial), el mismo que la lectura del panel deja ver al
    /// no ofrecer la acción. La lectura del panel usa la sobrecarga por lotes de este mismo método.
    /// </para>
    /// </summary>
    public static async Task<AccionesCredencial> AccionesAsync(
        Guid tenantOrigenId, Guid trabajadorOrigenId, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IAlcanceDatosService alcanceDatos, IInvalidadorAlcance invalidadorAlcance, CancellationToken cancellationToken) =>
        (await AccionesAsync([(tenantOrigenId, trabajadorOrigenId)], contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance,
            cancellationToken, cotejarIdentidad: false))
        [(tenantOrigenId, trabajadorOrigenId)];

    /// <summary>
    /// La misma regla que la sobrecarga de un Trabajador, para varios Trabajadores con pocas consultas: una lectura de
    /// asignaciones por Tenant TEC y otra de cotejo en el panel, una de evidencias y dos de contratos. Devuelve una entrada por cada par pedido.
    ///
    /// <para>
    /// <b>Una sola foto.</b> Las lecturas van dentro de <see cref="IContratosAccesoQueryContext.EnInstantaneaDeLecturaAsync{T}"/>
    /// (REPEATABLE READ de solo lectura; las evidencias comparten el mismo <c>DbContext</c>). Sin ella, durante un relevo entre
    /// contratos de otra cartera (se retira la asignación de uno y se confirma la de otro), la lectura de asignaciones podría ver
    /// el estado anterior y la de contratos o evidencias el posterior, concluir que ningún contrato sostiene la credencial y
    /// habilitar la revocación subsidiaria (revisión de Codex de la #447). Al emitir y regenerar se vuelve a comprobar bajo
    /// bloqueo la vigencia del contrato, de su Centro y de la asignación que dieron la instantánea del carné, con todos los
    /// contratos en los que el Trabajador tiene una evidencia y sus Centros bloqueados (A-3, A-4). Antes de guardar se
    /// coteja bajo bloqueo el documento de la misma evidencia Aceptada con la ficha actual del Trabajador.
    /// </para>
    ///
    /// <para>
    /// <b>La cartera, también en la foto.</b> El alcance de datos está memoizado por circuito y
    /// <c>InvalidacionAlcanceBehavior</c> lo descarta una sola vez por Command, fuera de la estrategia de reintentos. Cada
    /// intento empieza descartándolo (<see cref="IInvalidadorAlcance.Invalidar"/>), como hace
    /// <c>BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync</c> y <c>TransaccionDeComando</c>: una Asignación de Cartera
    /// cerrada entre dos intentos no sigue valiendo en el segundo.
    /// </para>
    ///
    /// <para>
    /// El panel evalúa los contratos con <paramref name="diaDeLaBase"/>, el día que filtra las asignaciones.
    /// Si el día de la aplicación ya es otro no se propone revisar el fin de la relación.
    /// Revocar hace su propia comprobación bajo bloqueo.
    /// </para>
    /// </summary>
    public static Task<IReadOnlyDictionary<(Guid TenantOrigenId, Guid TrabajadorOrigenId), AccionesCredencial>> AccionesAsync(
        IReadOnlyCollection<(Guid TenantOrigenId, Guid TrabajadorOrigenId)> trabajadores, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IAlcanceDatosService alcanceDatos, IInvalidadorAlcance invalidadorAlcance,
        CancellationToken cancellationToken, bool cotejarIdentidad = true, DateOnly? diaDeLaBase = null) =>
        contratosContext.EnInstantaneaDeLecturaAsync(
            ct => AccionesEnLaFotoAsync(
                trabajadores, contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance, cotejarIdentidad, ct, diaDeLaBase),
            cancellationToken);

    internal static async Task<bool> PermiteFinTrasBloqueoAsync(Guid contratoId, CredencialAcceso credencial,
        IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias, IAlcanceDatosService alcance,
        IInvalidadorAlcance invalidador, CancellationToken ct)
    {
        var par = (credencial.TenantOrigenId, credencial.TrabajadorOrigenId);
        var acciones = await AccionesEnLaFotoAsync([par], contratos, evidencias, alcance, invalidador, false, ct);
        return acciones[par].PermiteRevisarFin(contratoId);
    }

    private static async Task<IReadOnlyDictionary<(Guid TenantOrigenId, Guid TrabajadorOrigenId), AccionesCredencial>> AccionesEnLaFotoAsync(
        IReadOnlyCollection<(Guid TenantOrigenId, Guid TrabajadorOrigenId)> trabajadores, IContratosAccesoQueryContext contratosContext,
        IEvidenciasInboundQueryContext evidenciasContext, IAlcanceDatosService alcanceDatos, IInvalidadorAlcance invalidadorAlcance,
        bool cotejarIdentidad, CancellationToken cancellationToken, DateOnly? diaDeLaBase = null)
    {
        // Dentro de la foto y antes de la primera lectura de alcance, en cada intento: si la estrategia de ejecución reintenta,
        // la cartera se vuelve a calcular en la foto nueva y no llega memoizada del intento anterior (Codex, ronda 2 de la #447).
        invalidadorAlcance.Invalidar();
        var pares = trabajadores.ToHashSet();
        var resultado = pares.ToDictionary(p => p, _ => AccionesCredencial.Ninguna);
        if (pares.Count == 0)
            return resultado;

        var tenantIds = pares.Select(p => p.TenantOrigenId).Distinct().ToList();
        var trabajadorIds = pares.Select(p => (Guid?)p.TrabajadorOrigenId).Distinct().ToList();
        Guid? trabajadorUnico = pares.Count == 1 ? pares.Single().TrabajadorOrigenId : null;

        // Asignaciones confirmadas y vigentes en contratos Activo de todo el Tenant TCE: sin la cartera, para saber si la
        // credencial la sostiene también un contrato de otra Asignación de Cartera.
        // El panel y Revocar deciden con la misma lectura. El cotejo incluye también denegaciones informativas
        // que no pueden sostener el carné ni alterar la revocación subsidiaria.
        var asignadas = new HashSet<(Guid TenantOrigenId, Guid TrabajadorId, Guid ContratoAccesoId, Guid CentroId)>();
        var cotejos = new Dictionary<(Guid TenantOrigenId, Guid TrabajadorId, Guid ContratoAccesoId, Guid CentroId), AsignacionIndividualConfirmada>();
        foreach (var tenantId in tenantIds)
        {
            foreach (var a in await contratosContext.ListarAsignacionesConfirmadasAsync(tenantId, null, trabajadorUnico, cancellationToken))
                asignadas.Add((tenantId, a.TrabajadorId, a.ContratoAccesoId, a.CentroId));
            if (cotejarIdentidad)
                foreach (var a in await contratosContext.ListarAsignacionesConfirmadasAsync(tenantId, null, trabajadorUnico, cancellationToken, cotejarIdentidad: true))
                    cotejos[(tenantId, a.TrabajadorId, a.ContratoAccesoId, a.CentroId)] = a;
        }

        var aceptadas = (await evidenciasContext.EvidenciasInbound
                .Where(EvidenciasInboundProyeccion.AceptadaEnConsulta)
                .Where(e => tenantIds.Contains(e.TenantOrigenId) && trabajadorIds.Contains(e.TrabajadorOrigenId))
                .Select(e => new { e.TenantOrigenId, e.TrabajadorOrigenId, e.ContratoAccesoId })
                .Distinct()
                .ToListAsync(cancellationToken))
            .Where(e => e.TrabajadorOrigenId is { } t && pares.Contains((e.TenantOrigenId, t)))
            .Select(e => (Par: (e.TenantOrigenId, e.TrabajadorOrigenId!.Value), e.ContratoAccesoId))
            .ToList();
        if (aceptadas.Count == 0)
            return resultado;

        var contratoIds = aceptadas.Select(e => e.ContratoAccesoId)
            .Union(asignadas.Where(a => pares.Contains((a.TenantOrigenId, a.TrabajadorId))).Select(a => a.ContratoAccesoId)).ToList();
        var hoy = diaDeLaBase ?? DiaDeNegocio.Hoy();
        var centrosVigentes = contratosContext.CentrosVigentes;
        var contratos = (await contratosContext.ContratosAcceso
                .Where(c => contratoIds.Contains(c.Id))
                .Select(c => new
                {
                    c.Id,
                    c.CentroId,
                    Vivo = c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal == null,
                    // Un Activo con cierre real (relevo azul/verde) da acceso hasta ese día, inclusive: hoy aún no ha
                    // terminado. Un Finalizado o un Suspendido ya no lo dan.
                    Terminado = (c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal < hoy)
                        || ((c.Estado == EstadoContratoAcceso.Finalizado || c.Estado == EstadoContratoAcceso.Suspendido)
                            && c.FechaCierreReal <= hoy)
                        || ((c.Estado == EstadoContratoAcceso.Finalizado || c.Estado == EstadoContratoAcceso.Activo
                             || c.Estado == EstadoContratoAcceso.Suspendido)
                            && c.FechaCierreReal == null && c.FechaFin < hoy),
                    CentroVigente = centrosVigentes.Contains(c.CentroId),
                })
                .ToListAsync(cancellationToken))
            .ToDictionary(c => c.Id);
        var enLaCartera = (await (await ContratoAccesoAutorizacion.VisiblesAsync(
                    contratosContext.ContratosAcceso.Where(c => contratoIds.Contains(c.Id)), alcanceDatos, cancellationToken))
                .Select(c => c.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var porSujeto = aceptadas.ToLookup(e => e.Par, e => e.ContratoAccesoId);
        var conVinculo = asignadas
            .Where(a => !contratos.TryGetValue(a.ContratoAccesoId, out var c) || !c.Terminado)
            .Select(a => (a.TenantOrigenId, a.TrabajadorId)).ToHashSet();
        bool? gestion = null;
        var mismoDia = true;
        HashSet<Guid>? centros = null;
        foreach (var par in pares)
        {
            var conAceptada = porSujeto[par].Distinct().ToList();
            var sostenedores = conAceptada
                .Where(id => contratos.TryGetValue(id, out var c) && c.Vivo
                             && asignadas.Contains((par.TenantOrigenId, par.TrabajadorOrigenId, id, c.CentroId)))
                .ToList();
            var revocar = sostenedores.Count > 0
                ? sostenedores.Any(enLaCartera.Contains)
                : conAceptada.Any(enLaCartera.Contains);
            // A-4: un contrato de un Centro dado de baja sigue contando para revocar y para exigir alcance al regenerar, pero
            // no basta para emitir ni para regenerar.
            var operativos = sostenedores.Where(id => contratos[id].CentroVigente).ToList();
            var regenerar = operativos.Count > 0 && sostenedores.All(enLaCartera.Contains);
            var visibles = operativos.Where(enLaCartera.Contains).ToList();
            AsignacionIndividualConfirmada? Cotejo(Guid id) =>
                cotejos.GetValueOrDefault((par.TenantOrigenId, par.TrabajadorOrigenId, id, contratos[id].CentroId));
            var reemitir = cotejarIdentidad && conAceptada.Any(id => enLaCartera.Contains(id) && Cotejo(id)?.RequiereReemision == true);
            var faltaValidar = cotejarIdentidad && visibles.Count > 0 && visibles.All(id => Cotejo(id)?.FaltaValidarDocumento != false);
            // Una suspensión, una asignación retirada o un contrato futuro no acreditan el fin de la relación.
            // Solo se propone revisar si todas las evidencias aceptadas remiten a contratos ya terminados.
            var revisar = revocar && sostenedores.Count == 0
                && conAceptada.All(id => contratos.TryGetValue(id, out var c) && c.Terminado)
                && !conVinculo.Contains(par);
            IReadOnlyList<Guid> finalizados = [];
            if (revisar && gestion is null)
            {
                gestion = await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken);
                if (gestion == true)
                {
                    centros = (await alcanceDatos.CentrosVisiblesAsync(cancellationToken))?.ToHashSet();
                    mismoDia = diaDeLaBase is null || DiaDeNegocio.Hoy() == hoy;
                }
            }
            if (revisar && gestion == true && mismoDia)
            {
                finalizados = conAceptada.Where(id => enLaCartera.Contains(id)
                    && (centros is null || centros.Contains(contratos[id].CentroId)
                        // El criterio de ContratoAccesoAutorizacion.CentroVisibleODeBajaAsync, con lo ya leído en esta foto.
                        || (!contratos[id].CentroVigente && !AmbitoComunicacionesSoloInbound.Activo))).ToArray();
            }
            resultado[par] = new AccionesCredencial(visibles, regenerar, revocar, reemitir, faltaValidar)
            {
                FinalizadosVisibles = finalizados
            };
        }

        return resultado;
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

/// <summary>Lo que el actor puede hacer con la credencial de un Trabajador (<see cref="SujetoAcreditable"/>, R4-01).</summary>
/// <param name="SostenedoresEnLaCartera">
/// Los contratos de acceso de la Asignación de Cartera del actor que hoy sostienen la credencial (Activo, sin cierre real, con
/// asignación individual confirmada y vigente y evidencia Aceptada) y cuyo Centro no está dado de baja (A-4).
/// </param>
/// <param name="Regenerar">
/// Alguno de los contratos que la sostienen tiene su Centro vigente, y todos los que la sostienen están en la Asignación de Cartera.
/// </param>
/// <param name="Revocar">
/// Un contrato de la cartera la sostiene o, si ya no la sostiene ninguno del Tenant TCE, uno de la cartera tiene una evidencia
/// Aceptada del Trabajador.
/// </param>
/// <param name="RequiereReemision">La credencial Emitida ya no permite entrar. Sin ficha vigente del Trabajador solo cabe revocarla.</param>
/// <param name="FaltaValidarDocumento">Ninguna evidencia Aceptada de los contratos visibles y operativos coincide.</param>
internal sealed record AccionesCredencial(
    IReadOnlyList<Guid> SostenedoresEnLaCartera, bool Regenerar, bool Revocar,
    bool RequiereReemision = false, bool FaltaValidarDocumento = false)
{
    public static AccionesCredencial Ninguna { get; } = new([], false, false);

    internal IReadOnlyList<Guid> FinalizadosVisibles { get; init; } = [];
    internal bool PermiteRevisarFin(Guid contratoId) => contratoId != Guid.Empty && FinalizadosVisibles.Contains(contratoId);

    public bool Emitir => SostenedoresEnLaCartera.Count > 0;
}

public static class CredencialAccesoErrores
{
    /// <summary>Una sola respuesta para «no existe» y «no lo ves»: no dice cuál de las dos falla.</summary>
    public static readonly Error NoEncontrada = Error.Crear(
        "CredencialAcceso.NoEncontrada", "No encontramos al Trabajador o su credencial de acceso.");

    public static readonly Error FaltaValidarDocumento = Error.Crear(
        "CredencialAcceso.FaltaValidarDocumento", "Primero hay que validar una evidencia con el documento de identidad actual del Trabajador.");

    public static readonly Error YaEmitida = Error.Crear(
        "CredencialAcceso.YaEmitida", "Este Trabajador ya tiene una credencial de acceso emitida. Regenérala o revócala.");

    public static readonly Error EstadoNoAdmite = Error.Crear(
        "CredencialAcceso.EstadoNoAdmite", "La credencial no está en un estado que admita este cambio.");

    public static readonly Error Conflicto = Error.Crear(
        "CredencialAcceso.Conflicto", "La credencial cambió mientras la modificabas. Vuelve a abrirla e inténtalo de nuevo.");
}
