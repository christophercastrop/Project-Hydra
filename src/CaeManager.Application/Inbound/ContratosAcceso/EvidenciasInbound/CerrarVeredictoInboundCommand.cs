using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

public enum CierreVeredictoInbound
{
    /// <summary>Al pedir el cierre ya se podía aplicar, y se aplicó.</summary>
    Aplicado,

    /// <summary>
    /// Quedó <see cref="EstadoVeredictoInbound.Descartado"/>, sin evidencia, porque ya no podía aplicarse nunca. El Documento vuelve
    /// a la cola si se lista, igual que en los dos siguientes.
    /// </summary>
    Cerrado,

    /// <summary>Cerrado porque la autorización de lectura no está vigente. Podría volver.</summary>
    CerradoSinAutorizacion,

    /// <summary>Cerrado porque el archivo no se pudo leer o copiar. Podría ser pasajero.</summary>
    CerradoSinArchivo
}

/// <summary>
/// Cierra a mano un veredicto que no se puede aplicar (Chris, 2026-12-26): cualquier Gestor CAE con su Centro en la cartera, sea o
/// no quien lo dio. Primero intenta aplicarlo, como <see cref="MaterializarVeredictosInboundCommand"/>, y solo lo cierra si en ese
/// momento falla el almacén de archivos, la autorización de lectura no está vigente o ya no podría aplicarse nunca. Sin ese
/// intento sería un Deshacer fuera de plazo y sobre la decisión de otro. La Auditoría guarda quién lo cerró y por qué, con acción
/// propia. Quien subió la versión no la cierra, ni validación ni rechazo, propio o de otro (D-12). Con la autorización de lectura no
/// vigente no se sabe quién la subió: entonces solo cierran quien dio esa validación, a quien D-12 ya se le comprobó al darla, o un
/// Administrador (Chris, 2026-12-26). De un Documento ya retirado tampoco se sabe, pero ese veredicto se descarta solo.
/// Bajo impersonación, fuera de la cartera, ya resuelto o vencido hace menos de <see cref="Espera"/> responde
/// <see cref="VeredictoInboundErrores.NoEncontrado"/>, sin distinguirlo de uno que no existe.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record CerrarVeredictoInboundCommand(Guid VeredictoId) : ICommand<CierreVeredictoInbound>, IComandoInbound
{
    /// <summary>Lo que se deja a que se aplique solo desde que acabó su plazo de Deshacer.</summary>
    public static readonly TimeSpan Espera = TimeSpan.FromHours(1);
}

public class CerrarVeredictoInboundCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    IInvalidadorAlcance invalidadorAlcance,
    ICurrentUserService currentUser,
    IActorAuditoria actorAuditoria,
    IVeredictosInboundQueryContext veredictosContext,
    IVeredictoInboundRepository veredictos,
    IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>> registrar,
    ILectorDocumentosInbound lector,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    ILogger<CerrarVeredictoInboundCommandHandler> logger)
    : IRequestHandler<CerrarVeredictoInboundCommand, Result<CierreVeredictoInbound>>
{
    private const string RolAdministrador = "Administrador";

    public async Task<Result<CierreVeredictoInbound>> Handle(CerrarVeredictoInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo<CierreVeredictoInbound>(AutorizacionInboundErrores.SinCapacidad);

        var limite = reloj.GetUtcNow().UtcDateTime - CerrarVeredictoInboundCommand.Espera;
        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId
            || await GuardaD12.HayImpersonacionAsync(actorAuditoria)
            || await veredictosContext.VeredictosInbound.FirstOrDefaultAsync(v => v.Id == request.VeredictoId
                && v.Estado == EstadoVeredictoInbound.EnVentana && v.EfectivoDesdeUtc <= limite, cancellationToken) is not { } veredicto
            || !await PuedeLeerAsync(veredicto))
            return Result.Fallo<CierreVeredictoInbound>(VeredictoInboundErrores.NoEncontrado);

        string motivo;
        var (cierre, causa) = (CierreVeredictoInbound.Cerrado, CausaCierreVeredictoInbound.Definitiva);
        try
        {
            var aplicado = await registrar.Handle(MaterializarVeredictosInboundCommandHandler.RegistroDe(veredicto), cancellationToken);
            if (aplicado.EsExitoso)
                return Result.Exito(CierreVeredictoInbound.Aplicado);
            if (aplicado.Error == EvidenciaInboundErrores.ValidaLoQueSubio)
                return Result.Fallo<CierreVeredictoInbound>(VeredictoInboundErrores.SubidoPorQuienCierra);
            if (aplicado.Error != VeredictoInboundErrores.AutorizacionNoVigente
                && !MaterializarVeredictosInboundCommandHandler.EsDefinitivo(aplicado.Error, deQuienLlama: false))
                return Result.Fallo<CierreVeredictoInbound>(VeredictoInboundErrores.NoSePuedeCerrar);
            if (aplicado.Error == VeredictoInboundErrores.AutorizacionNoVigente)
                (cierre, causa) = (CierreVeredictoInbound.CerradoSinAutorizacion, CausaCierreVeredictoInbound.SinAutorizacion);
            motivo = aplicado.Error.Codigo;
        }
        catch (Exception error) when (MaterializarVeredictosInboundCommandHandler.EsDelAlmacen(error))
        {
            descarteCambios.DescartarCambiosPendientes();
            (cierre, causa) = (CierreVeredictoInbound.CerradoSinArchivo, CausaCierreVeredictoInbound.SinArchivo);
            motivo = DiagnosticoExcepcion.Describir(error);
        }

        // La cartera pudo retirarse mientras se intentaba aplicar: se vuelve a leer, sin el alcance memoizado de antes, antes de
        // listar el otro Tenant (cada listado deja allí su traza) y otra vez antes de guardar.
        invalidadorAlcance.Invalidar();
        if (!await PuedeLeerAsync(veredicto))
            return Result.Fallo<CierreVeredictoInbound>(VeredictoInboundErrores.NoEncontrado);
        if (await ErrorDeQuienCierraAsync() is { } noPuede)
            return Result.Fallo<CierreVeredictoInbound>(noPuede);

        invalidadorAlcance.Invalidar();
        var rastreado = await veredictos.ObtenerPorIdAsync(veredicto.Id, cancellationToken);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        if (rastreado is not { Estado: EstadoVeredictoInbound.EnVentana } || !rastreado.PasadaLaVentana(ahora)
            || !await PuedeLeerAsync(rastreado))
            return Result.Fallo<CierreVeredictoInbound>(VeredictoInboundErrores.NoEncontrado);
        rastreado.CerrarAMano(causa, ahora);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (VeredictoInboundErrores.LoCambioOtraVia(excepcion, veredicto.Id))
        {
            // Lo aplicó o lo cerró otra vía, o cambió la marca de ausencia de su original: aquí no se escribe nada.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo<CierreVeredictoInbound>(excepcion is DbUpdateConcurrencyException
                ? VeredictoInboundErrores.NoSePuedeCerrar : VeredictoInboundErrores.NoEncontrado);
        }
        logger.LogWarning("Veredicto Inbound {VeredictoId} cerrado a mano por {UsuarioId}, sin efectos: {Motivo}.", veredicto.Id, usuarioId, motivo);
        return Result.Exito(cierre);

        // Al aplicar, D-12 solo mira la validación: un rechazo lo puede aplicar quien subió la versión, pero no cerrarlo. La
        // autorización se mira después del listado: si acaba entre los dos, el listado vacío no pasa por «no la subió». Si faltaba
        // al intentar aplicarlo y ya ha vuelto, no se cierra: se puede aplicar. Tampoco si con ella vigente el Documento no se
        // lista y la causa no es definitiva: no se sabe quién subió la versión.
        async Task<Error?> ErrorDeQuienCierraAsync()
        {
            var original = (await lector.DocumentosAutorizadosAsync(veredicto.ContratoAccesoId, cancellationToken))
                .FirstOrDefault(d => d.DocumentoId == veredicto.DocumentoOrigenId);
            if (original is not null)
                await AusenciaDelOriginal.OlvidarAsync(veredicto.Id, veredictosContext, veredictos, unitOfWork, descarteCambios, cancellationToken);
            if (original is { SubidoPorQuienLee: true })
                return VeredictoInboundErrores.SubidoPorQuienCierra;
            // Con el original otra vez listado, que faltara ya no es causa definitiva: la decisión se puede aplicar.
            if (original is not null)
                return causa == CausaCierreVeredictoInbound.SinAutorizacion || motivo == VeredictoInboundErrores.OriginalRetirado.Codigo
                    ? VeredictoInboundErrores.NoSePuedeCerrar : null;
            if (await lector.AutorizacionDelContratoAsync(veredicto.ContratoAccesoId, cancellationToken) is { VigenteHoy: true })
                return causa == CausaCierreVeredictoInbound.Definitiva ? null : VeredictoInboundErrores.NoSePuedeCerrar;
            var loValido = veredicto.Tipo == TipoVeredictoInbound.Validado && veredicto.RegistradoPorUsuarioId == usuarioId;
            return loValido || await currentUser.ObtenerRolEfectivoAsync() == RolAdministrador
                ? null : VeredictoInboundErrores.CierraQuienValidoOAdministrador;
        }

        Task<bool> PuedeLeerAsync(VeredictoInbound v) =>
            LecturaInboundAutoridad.PuedeLeerAsync(v.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken);
    }
}
