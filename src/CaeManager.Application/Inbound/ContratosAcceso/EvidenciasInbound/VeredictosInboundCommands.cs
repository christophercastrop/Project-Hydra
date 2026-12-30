using CaeManager.Application.Inbound.Requisitos;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

public static class VeredictoInboundErrores
{
    public static readonly Error LoteNoAdmitido = Error.Crear(
        "VeredictoInbound.LoteNoAdmitido", "No se puede validar este conjunto de Centros. Revisa el Documento original y la selección.");

    public static readonly Error NoEncontrado = Error.Crear(
        "VeredictoInbound.NoEncontrado", "No encontramos el veredicto.");

    public static readonly Error EnVentana = Error.Crear(
        "VeredictoInbound.EnVentana", "Este Documento ya tiene un veredicto que todavía se puede deshacer. Espera a que se aplique.");

    public static readonly Error OtraDecisionMientras = Error.Crear(
        "VeredictoInbound.OtraDecisionMientras",
        "Mientras se guardaba tu decisión se registró otra sobre este Documento. Revísalo y vuelve a decidir.");

    public static readonly Error PlazoPasado = Error.Crear(
        "VeredictoInbound.PlazoPasado", "El plazo para deshacer el veredicto ha pasado.");

    public static readonly Error EnPlazo = Error.Crear(
        "VeredictoInbound.EnPlazo", "El veredicto todavía se puede deshacer: se aplica cuando termine su plazo.");

    public static readonly Error NoAplicable = Error.Crear(
        "VeredictoInbound.NoAplicable", "El veredicto ya no se puede aplicar.");

    public static readonly Error OriginalCambiado = Error.Crear(
        "VeredictoInbound.OriginalCambiado", "El archivo del Documento original cambió después del veredicto.");

    public static readonly Error OriginalRetirado = Error.Crear(
        "VeredictoInbound.OriginalRetirado", "El Documento original se renovó o se retiró después del veredicto.");

    public static readonly Error AutorizacionNoVigente = Error.Crear(
        "VeredictoInbound.AutorizacionNoVigente", "La autorización para leer los documentos de este contrato no está vigente.");

    public static readonly Error NoSePuedeCerrar = Error.Crear(
        "VeredictoInbound.NoSePuedeCerrar", "Esta decisión todavía no se puede cerrar. Vuelve a intentarlo más tarde.");

    public static readonly Error CierraQuienValidoOAdministrador = Error.Crear(
        "VeredictoInbound.CierraQuienValidoOAdministrador",
        "La autorización para leer este documento ya no está vigente: esta decisión solo la puede cerrar quien lo validó o un Administrador.");

    public static readonly Error SubidoPorQuienCierra = Error.Crear(
        "VeredictoInbound.SubidoPorQuienCierra", "Este documento lo subiste tú: esta decisión la cierra otra persona.");

    public static readonly Error RevisionInvalida = Error.Crear(
        "VeredictoInbound.RevisionInvalida", "Revisa los criterios marcados y confirma expresamente cualquier diferencia de identidad antes de validar.");

    public static readonly Error ArchivoNoExaminado = Error.Crear(
        "VeredictoInbound.ArchivoNoExaminado",
        "El archivo del documento no es el que habías recibido. Revísalo en el visor y vuelve a decidir.");

    public static readonly Error SoloConclusionNoAdmitida = Error.Crear(
        "VeredictoInbound.SoloConclusionNoAdmitida",
        "Un certificado de aptitud se registra con su conclusión, y el veredicto con Deshacer todavía no la admite.");

    // 23514 (check_violation): el SQLSTATE con el que el disparador TR_VeredictosInbound_SoloAvanza rechaza una transición.
    // El de autoría (42501) no entra.
    private const string ViolacionDeCheck = "23514";

    /// <summary>
    /// La clave con la que el proveedor deja el nombre de la restricción en <see cref="Exception.Data"/> del error de la base
    /// (Npgsql copia ahí los campos del error de PostgreSQL). Application no depende de Npgsql, así que no ve
    /// <c>PostgresException.ConstraintName</c>; lo comprueba con una excepción real del proveedor
    /// <c>DeshacerVeredictoFueraDeVentanaTests</c> en Web.Tests.
    /// </summary>
    public const string ClaveRestriccion = "ConstraintName";

    // Al descartar solo cabe la carrera por la fila terminal. PlazoDeshacer es exclusivo de Deshacer.
    private const string Terminal = "TR_VeredictosInbound_Terminal";

    private static string? RestriccionIncumplida(DbUpdateException excepcion) =>
        excepcion.InnerException is DbException { SqlState: ViolacionDeCheck } error
            ? error.Data[ClaveRestriccion] as string : null;

    internal static bool EsTerminal(DbUpdateException excepcion) => RestriccionIncumplida(excepcion) == Terminal;

    /// <summary>
    /// El guardado no se aplicó porque otra vía llegó antes a ese veredicto: ya es terminal o cambió su token
    /// (<see cref="VeredictoInbound.OriginalFaltaDesdeUtc"/>). Un conflicto de concurrencia de otra fila no es esto.
    /// </summary>
    internal static bool LoCambioOtraVia(DbUpdateException excepcion, Guid veredictoId) =>
        excepcion is DbUpdateConcurrencyException
            ? excepcion.Entries.Any(e => e.Entity is VeredictoInbound veredicto && veredicto.Id == veredictoId)
            : EsTerminal(excepcion);

    /// <summary>
    /// ¿La base rechazó deshacer porque el veredicto ya no estaba en su ventana? Solo un 23514 de las guardas de plazo y de
    /// estado terminal, identificadas por el nombre de su restricción, o un conflicto de concurrencia; cualquier otro fallo,
    /// también otro 23514 o uno sin nombre de restricción, sigue siendo un error.
    /// </summary>
    public static bool EsFueraDeVentana(DbUpdateException excepcion) =>
        excepcion is DbUpdateConcurrencyException
        || RestriccionIncumplida(excepcion) is "TR_VeredictosInbound_PlazoDeshacer" or Terminal;
}

/// <summary>
/// B-22 (R-2): el Gestor CAE del Tenant TCE da su veredicto sobre un Documento original del Tenant TEC, Validar o Rechazar con
/// causa y motivo, y queda en su ventana de Deshacer de 10 s sin efectos. La evidencia la crea después
/// <see cref="MaterializarVeredictosInboundCommand"/>.
/// </summary>
/// <param name="FechasVistas">Las fechas del original que vio el Gestor CAE, como en <see cref="RegistrarEvidenciaInboundCommand"/>.</param>
/// <param name="HuellaVista">
/// SHA-256, en hexadecimal y minúsculas, del archivo que se entregó completo al Gestor CAE antes de decidir. Si no es la del
/// original que se registra, no hay veredicto y responde <see cref="VeredictoInboundErrores.ArchivoNoExaminado"/>. Sin ella
/// tampoco lo hay: no consta que lo recibiera. El lote no la usa y la deja nula: la suya es la de su apertura protegida.
/// </param>
/// <param name="Rechazo">Con él, el veredicto es Rechazar; sin él, Validar.</param>
[AreaDelEncargo("ContratosAcceso")]
public record RegistrarVeredictoInboundCommand(
    Guid ContratoAccesoId, Guid DocumentoOrigenId, Guid TipoDocumentoId, FechasDocumentoVistas FechasVistas,
    string? HuellaVista, RechazoInicialEvidenciaInbound? Rechazo = null) : ICommand<Guid>, IComandoInbound
{
    public RevisionValidacionInbound Revision { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public VisualizacionInbound? Visualizacion { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public NumeroIdentidadVisto? IdentidadVista { get; init; }

    public LoteValidacionInbound? Lote { get; init; }
}

/// <summary>El plazo pertenece al veredicto guardado. Conserva el identificador que consumen los demás llamantes.</summary>
public sealed class ResultadoVeredictoInbound(Guid id, DateTimeOffset efectivoDesdeUtc)
    : Result<Guid>(id, true, Error.Ninguno)
{
    public DateTimeOffset EfectivoDesdeUtc { get; } = efectivoDesdeUtc;
}

public class RegistrarVeredictoInboundCommandValidator : AbstractValidator<RegistrarVeredictoInboundCommand>
{
    public RegistrarVeredictoInboundCommandValidator()
    {
        RuleFor(c => c.FechasVistas).NotNull();
        When(c => c.Rechazo is not null, () =>
        {
            RuleFor(c => c.Rechazo!.Causa).IsInEnum()
                .WithMessage("La causa del rechazo no es válida.")
                .Must((comando, causa) => causa != CausaRechazoEvidenciaInbound.Incompleto || comando.Lote is null)
                .WithMessage("No se puede marcar como incompleto en lote.");
            RuleFor(c => c.Rechazo!.Motivo).NotEmpty().WithMessage("Indica el motivo del rechazo.")
                .MaximumLength(VeredictoInbound.LongitudMaximaMotivoRechazo);
        });
    }
}

/// <summary>
/// Las mismas comprobaciones que <see cref="RegistrarEvidenciaInboundCommandHandler"/>, en el mismo orden y con los mismos
/// errores (capacidad, cartera, Centro vigente, D-12.2, registro del original, autorización vigente, D-12, fechas vistas, ámbito del tipo y que el
/// contrato lo pida hoy a ese sujeto),
/// más dos: un solo veredicto en ventana por par, y ninguno resuelto (deshecho, por ejemplo) después de que esta petición leyera los que había. Lee el binario del original para guardar su huella (la que comprobará la
/// materialización), la compara con la del archivo entregado a quien decide y no copia nada. La comprobación final y el alta van con el Documento original bloqueado
/// (<see cref="ISerializacionFechasDocumentoOriginal"/>, FOR UPDATE), el mismo bloqueo que toma el registro firme: un
/// veredicto y una evidencia del mismo par no pueden nacer a la vez.
/// </summary>
public partial class RegistrarVeredictoInboundCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    IContratosAccesoQueryContext contratosContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IActorAuditoria actorAuditoria,
    ILectorDocumentosInbound lector,
    IAlmacenOriginalesInbound almacenOriginales,
    IEvidenciasInboundQueryContext evidenciasContext,
    IVeredictosInboundQueryContext veredictosContext,
    IVeredictoInboundRepository veredictos,
    IUnitOfWork unitOfWork,
    TimeProvider reloj,
    ISerializacionFechasDocumentoOriginal serializacionFechas,
    IAcreditacionLoteInbound? acreditacion = null,
    IProteccionLoteInbound? proteccion = null)
    : IRequestHandler<RegistrarVeredictoInboundCommand, Result<Guid>>
{
    private sealed record OriginalPreparado(
        Guid UsuarioId, Guid TenantOrigen, DocumentoInboundDto Documento, ArchivoInboundDto Archivo, string Huella,
        bool OficialDeEmpresa, IReadOnlyCollection<Guid> VeredictosResueltos);

    private async Task<Result<OriginalPreparado>> PrepararAsync(RegistrarVeredictoInboundCommand request, CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? resueltos = null)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo<OriginalPreparado>(AutorizacionInboundErrores.SinCapacidad);

        if (!request.Revision.Admite(request.Rechazo is null))
            return Result.Fallo<OriginalPreparado>(VeredictoInboundErrores.RevisionInvalida);

        if (request.FechasVistas is null || request.Rechazo?.Causa == CausaRechazoEvidenciaInbound.Incompleto)
            new RegistrarVeredictoInboundCommandValidator().ValidateAndThrow(request);

        if (!await LecturaInboundAutoridad.PuedeLeerAsync(request.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken)
            || !await RecepcionDelCentro.AbiertaAsync(request.ContratoAccesoId, contratosContext, cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.NoEncontrada);

        // D-12.2, antes de leer el otro Tenant: bajo impersonación no se valida.
        if (request.Rechazo is null && await GuardaD12.HayImpersonacionAsync(actorAuditoria))
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);

        var tenantContratista = await contratosContext.ContratosAcceso
            .Where(c => c.Id == request.ContratoAccesoId)
            .Select(c => c.TenantContratistaId)
            .FirstOrDefaultAsync(cancellationToken);
        if (tenantContratista is not { } tenantOrigen)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.NoEncontrada);

        // Antes de mirar si hay uno en ventana: el que se resuelva desde aquí hasta el bloqueo se decidió a la vez que este.
        resueltos ??= await ResueltosAsync([request.ContratoAccesoId], request.DocumentoOrigenId, cancellationToken);

        var previo = await RegistroDelOriginal.LeerAsync(contratosContext, evidenciasContext, plantillasContext, tiposContext,
            request.ContratoAccesoId, request.DocumentoOrigenId, cancellationToken);
        if (previo.Cerrado)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.YaRegistrada);
        if (await EnVentanaAsync(request, cancellationToken))
            return Result.Fallo<OriginalPreparado>(VeredictoInboundErrores.EnVentana);

        var tipo = await tiposContext.TiposDocumento
            .Where(t => t.Id == request.TipoDocumentoId && !t.Archivado)
            .Select(t => new { t.SoloConclusionAptitud, t.AmbitoAplicacion, t.PerfilDocumentoOficial })
            .FirstOrDefaultAsync(cancellationToken);
        if (tipo is null)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.TipoNoEncontrado);

        var autorizacion = await lector.AutorizacionDelContratoAsync(request.ContratoAccesoId, cancellationToken);
        if (autorizacion is not { VigenteHoy: true })
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.NoEncontrada);

        var original = (await lector.DocumentosAutorizadosAsync(request.ContratoAccesoId, cancellationToken))
            .FirstOrDefault(d => d.DocumentoId == request.DocumentoOrigenId);
        if (original is null)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.NoEncontrada);

        if (previo.ImpideRegistro(original.SubidoUtc))
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.YaRegistrada);

        // D-12: nadie valida la versión que subió él mismo. Rechazar no se bloquea.
        if (request.Rechazo is null && original.SubidoPorQuienLee)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.ValidaLoQueSubio);

        if (!request.FechasVistas!.CoincidenCon(original.FechaEmision, original.FechaVencimiento))
            return Result.Fallo<OriginalPreparado>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        if (request.Rechazo is null && original.FechaEmision > DiaDeNegocio.Hoy(reloj))
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.EmisionFutura);

        // El veredicto no guarda la conclusión de aptitud: un certificado de solo conclusión sigue sin veredicto previo.
        if (tipo.SoloConclusionAptitud || original.SoloConclusionAptitud)
            return Result.Fallo<OriginalPreparado>(VeredictoInboundErrores.SoloConclusionNoAdmitida);

        if (tipo.AmbitoAplicacion != (original.TrabajadorId is null ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador))
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.TipoNoEncontrado);
        if (!await TiposPedidosInbound.AdmiteDecisionAsync(contratosContext, plantillasContext, tiposContext, request.ContratoAccesoId,
                original, request.TipoDocumentoId, DiaDeNegocio.Hoy(reloj), cancellationToken))
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.TipoNoEncontrado);

        // Antes de abrir el original: quien no lo ha recibido no deja una apertura en el Tenant de la Empresa contratista.
        if (request is { Lote: null, HuellaVista: null })
            return Result.Fallo<OriginalPreparado>(VeredictoInboundErrores.ArchivoNoExaminado);

        var archivo = await lector.ArchivoAutorizadoAsync(request.ContratoAccesoId, request.DocumentoOrigenId, cancellationToken);
        if (archivo is null)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.OriginalSinArchivo);
        if (archivo.SoloConclusionAptitud || archivo.SoloConclusionAptitud != original.SoloConclusionAptitud)
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.NoEncontrada);
        if (!OriginalesInbound.EsDelTenantDelContrato(archivo, tenantOrigen))
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.OriginalSinArchivo);

        string huella;
        try
        {
            var contenido = await OriginalesInbound.LeerAsync(almacenOriginales, archivo, cancellationToken);
            huella = Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();
        }
        catch (Exception error) when (AperturaDeArchivo.NoLlegoAAbrirse(error))
        {
            return Result.Fallo<OriginalPreparado>(EvidenciaInboundErrores.OriginalSinArchivo);
        }
        return Result.Exito(new OriginalPreparado(usuarioId, tenantOrigen, original, archivo, huella,
            original.TrabajadorId is null && tipo.PerfilDocumentoOficial != PerfilDocumentoOficial.Ninguno, resueltos));
    }

    public async Task<Result<Guid>> Handle(RegistrarVeredictoInboundCommand request, CancellationToken cancellationToken)
    {
        if (request.Lote is { } lote)
            return await RegistrarLoteAsync(request, lote, cancellationToken);

        var preparado = await PrepararAsync(request, cancellationToken);
        if (preparado.EsFallido)
            return Result.Fallo<Guid>(preparado.Error);
        var (usuarioId, tenantOrigen, original, archivo, huella, oficialDeEmpresa, resueltos) = preparado.Valor;

        var sello = await currentUser.ObtenerHuellaSelloDeLaSesionAsync();
        return await serializacionFechas.EjecutarAsync<Result<Guid>>(request.ContratoAccesoId, request.DocumentoOrigenId, archivo.ArchivoUrl,
            async ct => await LecturaInboundAutoridad.PuedeLeerAsync(request.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, ct)
                    && await RecepcionDelCentro.AbiertaAsync(request.ContratoAccesoId, contratosContext, ct)
                ? null : Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada),
            async (listado, bloqueado, ct) =>
            {
                if (listado is null || bloqueado is null)
                    return Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
                if (listado.AmbitoOriginal != preparado.Valor.Documento.AmbitoOriginal
                    || !await TiposPedidosInbound.AdmiteDecisionAsync(contratosContext, plantillasContext, tiposContext,
                        request.ContratoAccesoId, listado, request.TipoDocumentoId, DiaDeNegocio.Hoy(reloj), ct))
                    return Result.Fallo<Guid>(EvidenciaInboundErrores.TipoNoEncontrado);
                if (await ErrorDelParAsync(request, listado.SubidoUtc, resueltos, ct) is { } error)
                    return Result.Fallo<Guid>(error);
                if (!bloqueado.CoincidenCon(listado)
                    || !request.FechasVistas.CoincidenCon(bloqueado.FechaEmision, bloqueado.FechaVencimiento)
                    || !bloqueado.ArchivoCoincide)
                    return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
                if (request.Rechazo is null && !await serializacionFechas.CotejarNumeroVistoAsync(
                    request.IdentidadVista, tenantOrigen, request.ContratoAccesoId, original.TrabajadorId, listado, ct, [original]))
                    return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
                // Con la fila bloqueada y la misma referencia de archivo, la huella leída es la del original vigente.
                if (request.HuellaVista != huella || (request.Rechazo is null
                    && request.Visualizacion?.Corresponde(usuarioId, request.DocumentoOrigenId, huella) != true))
                    return Result.Fallo<Guid>(VeredictoInboundErrores.ArchivoNoExaminado);

                var objeto = new VeredictoInbound.Objeto(request.ContratoAccesoId, tenantOrigen, request.DocumentoOrigenId, huella,
                    request.TipoDocumentoId, bloqueado.FechaEmision, bloqueado.FechaVencimiento)
                { Revision = request.Revision };
                // Solo la revisión manual de Empresa admite captura oficial. Se vuelve a resolver
                // el requisito bajo el bloqueo del original, sin consultar la propuesta ciega.
                var contrato = oficialDeEmpresa ? await contratosContext.ContratosAcceso.AsNoTracking()
                    .Include(c => c.Participaciones).SingleOrDefaultAsync(c => c.Id == request.ContratoAccesoId, ct) : null;
                var hoy = DiaDeNegocio.Hoy(reloj);
                var exigencias = contrato is null ? null : await ValoradorRequisitoInbound.ExigidosAsync(
                    contratosContext, plantillasContext, tiposContext, contrato.CentroId, [contrato], hoy, false, ct);
                // La hora se toma al guardar: la base la compara con su reloj con 5 s de tolerancia.
                var ahora = reloj.GetUtcNow().UtcDateTime;
                var criterio = contrato is not null && exigencias is not null && hoy == DiaDeNegocio.De(ahora)
                    ? CotejoOficialSombraInbound.CriterioAlDecidir(contrato.TenantId, objeto, exigencias,
                        contrato.PaisEmpresaContratista, ahora) : null;
                var veredicto = request.Rechazo is { } rechazo
                    ? VeredictoInbound.Rechazar(objeto, ViaVeredictoInbound.Manual, rechazo.Causa, rechazo.Motivo, usuarioId, ahora, criterio, sello)
                    : VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, usuarioId, ahora, criterio, sello);
                await veredictos.AgregarAsync(veredicto, ct);
                await unitOfWork.SaveChangesAsync(ct);
                return new ResultadoVeredictoInbound(veredicto.Id, veredicto.EfectivoDesdeUtc);
            }, cancellationToken);
    }

    // La revalidación tampoco puede solaparse con un veredicto en ventana. Ni una petición que esperaba el bloqueo puede volver a
    // decidir lo que otra decidió y deshizo entretanto: quien deshizo espera que no quede nada.
    private async Task<Error?> ErrorDelParAsync(RegistrarVeredictoInboundCommand request, DateTime subida,
        IReadOnlyCollection<Guid> resueltos, CancellationToken ct)
    {
        var previo = await RegistroDelOriginal.LeerAsync(contratosContext, evidenciasContext, plantillasContext, tiposContext,
            request.ContratoAccesoId, request.DocumentoOrigenId, ct);
        if (previo.ImpideRegistro(subida))
            return EvidenciaInboundErrores.YaRegistrada;
        if (await EnVentanaAsync(request, ct))
            return VeredictoInboundErrores.EnVentana;
        return await DelPar(request).AnyAsync(v => !resueltos.Contains(v.Id), ct)
            ? VeredictoInboundErrores.OtraDecisionMientras : null;
    }

    private Task<bool> EnVentanaAsync(RegistrarVeredictoInboundCommand request, CancellationToken ct) =>
        DelPar(request).AnyAsync(v => v.Estado == EstadoVeredictoInbound.EnVentana, ct);

    // Sin los que siguen en ventana: si uno se deshace después de esta lectura, tiene que notarse.
    private async Task<IReadOnlyCollection<Guid>> ResueltosAsync(Guid[] contratos, Guid documentoId, CancellationToken ct) =>
        await veredictosContext.VeredictosInbound
            .Where(v => contratos.Contains(v.ContratoAccesoId) && v.DocumentoOrigenId == documentoId
                && v.Estado != EstadoVeredictoInbound.EnVentana)
            .Select(v => v.Id).ToListAsync(ct);

    private IQueryable<VeredictoInbound> DelPar(RegistrarVeredictoInboundCommand request) =>
        veredictosContext.VeredictosInbound.Where(
            v => v.ContratoAccesoId == request.ContratoAccesoId && v.DocumentoOrigenId == request.DocumentoOrigenId);
}

/// <summary>
/// B-22 (R-2): quien dio el veredicto lo deshace dentro de su ventana (≤ 10 s). Sin efectos que revertir: el veredicto
/// todavía no dejó evidencia, copia ni aviso. Un veredicto de otro usuario, o de un contrato fuera de su cartera, responde
/// «no encontrado». La base repite el mismo usuario y el plazo con su reloj (disparador <c>TR_VeredictosInbound_SoloAvanza</c>);
/// si rechaza el guardado porque la ventana acabó o la materialización ganó entre la lectura y el guardado, responde
/// <see cref="VeredictoInboundErrores.PlazoPasado"/> como si la ventana ya hubiera pasado al leer.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record DeshacerVeredictoInboundCommand(Guid VeredictoId) : ICommand, IComandoInbound
{
    public string? ComprobanteLote { get; init; }
}

public class DeshacerVeredictoInboundCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IVeredictoInboundRepository veredictos,
    IUnitOfWork unitOfWork,
    TimeProvider reloj,
    IDescarteCambiosPendientes descarteCambios,
    IProteccionLoteInbound? proteccion = null,
    ITransaccionDeComando? transaccion = null,
    IActorAuditoria? actorAuditoria = null)
    : IRequestHandler<DeshacerVeredictoInboundCommand, Result>
{
    public async Task<Result> Handle(DeshacerVeredictoInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(VeredictoInboundErrores.NoEncontrado);

        if (request.ComprobanteLote is { } comprobante)
        {
            var conjunto = proteccion?.LeerConjunto(comprobante);
            if (transaccion is null || conjunto is null || conjunto.UsuarioId != usuarioId
                || conjunto.Veredictos is not { Length: > 0 and <= AcreditacionLoteInbound.Maximo }
                || conjunto.Veredictos[0] != request.VeredictoId)
                return Result.Fallo(VeredictoInboundErrores.NoEncontrado);

            return await transaccion.EjecutarAsync(ct => DeshacerLoteAsync(conjunto, ct), cancellationToken);
        }

        var veredicto = await veredictos.ObtenerPorIdAsync(request.VeredictoId, cancellationToken);
        if (veredicto is null || veredicto.Via != ViaVeredictoInbound.Manual || veredicto.RegistradoPorUsuarioId != usuarioId
            || !await LecturaInboundAutoridad.PuedeLeerAsync(veredicto.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken))
            return Result.Fallo(VeredictoInboundErrores.NoEncontrado);

        var ahora = reloj.GetUtcNow().UtcDateTime;
        if (veredicto.Estado != EstadoVeredictoInbound.EnVentana || ahora > veredicto.EfectivoDesdeUtc || ahora < veredicto.RegistradoEnUtc)
            return Result.Fallo(VeredictoInboundErrores.PlazoPasado);

        veredicto.Deshacer(usuarioId, ahora);
        return await GuardarAsync(cancellationToken);
    }

    private async Task<Result> DeshacerLoteAsync(ConjuntoVeredictosInbound conjunto, CancellationToken ct)
    {
        if (actorAuditoria is null || await GuardaD12.HayImpersonacionAsync(actorAuditoria))
            return Result.Fallo(VeredictoInboundErrores.NoEncontrado);

        var lote = new List<VeredictoInbound>();
        foreach (var id in conjunto.Veredictos.Order())
        {
            var fila = await veredictos.ObtenerBloqueadoAsync(id, ct);
            if (fila is null || fila.Via != ViaVeredictoInbound.Lote || fila.TenantId != conjunto.TenantTceId
                || fila.RegistradoPorUsuarioId != conjunto.UsuarioId)
                return Result.Fallo(VeredictoInboundErrores.NoEncontrado);
            lote.Add(fila);
        }

        foreach (var fila in lote)
        {
            if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, ct)
                || await currentUser.ObtenerUsuarioActualIdAsync() != conjunto.UsuarioId
                || !await LecturaInboundAutoridad.PuedeLeerAsync(fila.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, ct))
                return Result.Fallo(VeredictoInboundErrores.NoEncontrado);
        }

        var ahora = reloj.GetUtcNow().UtcDateTime;
        if (lote.Any(v => v.Estado != EstadoVeredictoInbound.EnVentana || ahora > v.EfectivoDesdeUtc || ahora < v.RegistradoEnUtc))
            return Result.Fallo(VeredictoInboundErrores.PlazoPasado);

        foreach (var fila in lote)
            fila.Deshacer(conjunto.UsuarioId, ahora);
        return await GuardarAsync(ct);
    }

    private async Task<Result> GuardarAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (VeredictoInboundErrores.EsFueraDeVentana(excepcion))
        {
            // La lectura no bloquea la fila: entre ella y el guardado, la ventana pudo acabar según el reloj de la base o la
            // materialización pudo ganar. El disparador lo rechaza y se responde como un plazo pasado, sin dejar el cambio
            // pendiente en el contexto.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(VeredictoInboundErrores.PlazoPasado);
        }
        return Result.Exito();
    }
}

/// <summary>
/// B-22 (DECISION_LOG 2026-12-11, decisión 2, corregida el 2026-12-12 con la opción A): materializa los veredictos cuya
/// ventana ya pasó, en el contexto de quien llama. Lo pide la cola de validación al leerse y, si está encendido, el servidor de
/// una en una (<see cref="SoloElPedido"/>).
/// No solo los suyos: también los de otro Gestor CAE del mismo Tenant, siempre que el contrato esté en la cartera de quien
/// llama (la consulta solo toma esos, con la regla de <see cref="LecturaInboundAutoridad.LegiblesAsync"/>), para que un
/// veredicto cuyo autor no vuelve a la cola no deje su par bloqueado. Cada veredicto se materializa con
/// <see cref="RegistrarEvidenciaInboundCommand"/> y su <c>VeredictoId</c>, que repite la capacidad, la cartera, D-12 y las
/// fechas, comprueba la huella y guarda la evidencia, a nombre de quien dio el veredicto, y la transición en el mismo
/// guardado. Si sus efectos ya no pueden aplicarse nunca (el original o su archivo cambiaron, el original
/// sigue sin listarse un día después de la primera vez que faltó, o el par ya tiene evidencia), el veredicto se descarta, con la cartera comprobada, y libera su par; el motivo queda en el registro. Lo que puede ser
/// pasajero («no encontrado» por la cartera o la autorización de hoy, o un archivo guardado que no se pudo leer o copiar) lo deja
/// en ventana para la siguiente lectura y sigue con los demás. Un fallo del almacén se lanza después de probarlos todos.
/// Deshacer sigue siendo solo de quien dio el veredicto y dentro de su ventana (<see cref="DeshacerVeredictoInboundCommand"/>).
/// Bajo impersonación no materializa nada. El aviso diferido a la Empresa contratista es de B-31.
/// </summary>
/// <param name="VeredictoId">
/// El que se prueba primero, para que el tope no lo deje fuera cuando la pantalla lo pide al vencer su plazo. Solo da prioridad:
/// sale de los mismos candidatos, así que uno de otro Tenant, fuera de la Asignación de Cartera o sin vencer no se toma y no se
/// distingue de uno que no existe.
/// </param>
[AreaDelEncargo("ContratosAcceso")]
public record MaterializarVeredictosInboundCommand(Guid? VeredictoId = null) : ICommand<int>, IComandoInbound
{
    /// <summary>
    /// Solo el pedido, y solo si es un Validar de quien llama: lo que aplica el servidor con la identidad de su autor
    /// (<c>AplicacionDecisionesInboundHostedService</c>). Un rechazo se queda fuera porque, a diferencia de Validar, se admite
    /// bajo impersonación y la decisión no guarda si la hubo. Nunca amplía lo que se aplicaría sin él.
    /// </summary>
    public bool SoloElPedido { get; init; }
}

public class MaterializarVeredictosInboundCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IActorAuditoria actorAuditoria,
    IVeredictosInboundQueryContext veredictosContext,
    IVeredictoInboundRepository veredictos,
    IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>> registrar,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    ILogger<MaterializarVeredictosInboundCommandHandler> logger)
    : IRequestHandler<MaterializarVeredictosInboundCommand, Result<int>>
{
    /// <summary>Tope por llamada: la cola no espera a más.</summary>
    public const int MaximoPorLlamada = 25;

    // Lecturas con más candidatos que el tope, por usuario y en este proceso. No es estado de negocio: solo reparte las plazas
    // del tope entre lecturas; si el proceso se reinicia, vuelve a empezar y sigue avanzando.
    private static readonly ConcurrentDictionary<Guid, long> LecturasPorUsuario = new();

    private static int SiguienteInicio(Guid usuarioId, int total)
    {
        var lectura = (ulong)LecturasPorUsuario.AddOrUpdate(usuarioId, 0, (_, anterior) => anterior + 1);
        return (int)(lectura * MaximoPorLlamada % (ulong)total);
    }

    public async Task<Result<int>> Handle(MaterializarVeredictosInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo<int>(AutorizacionInboundErrores.SinCapacidad);
        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId
            || await GuardaD12.HayImpersonacionAsync(actorAuditoria))
            return Result.Exito(0);

        // Los de su cartera, sean suyos o de otro Gestor CAE: los de fuera ni se leen, para que no ocupen el tope.
        var legibles = await LecturaInboundAutoridad.LegiblesAsync(contratosContext.ContratosAcceso, alcanceDatos, currentUser, cancellationToken);
        var limite = reloj.GetUtcNow().UtcDateTime;
        var aplicables = veredictosContext.VeredictosInbound
            .Where(v => v.Estado == EstadoVeredictoInbound.EnVentana && v.EfectivoDesdeUtc < limite
                && legibles.Any(c => c.Id == v.ContratoAccesoId));
        if (request.SoloElPedido)
        {
            // El servicio abre la identidad con el sello vigente de la cuenta. Aquí se exige además
            // que esa identidad corresponda a la sesión que dejó este veredicto concreto.
            var sello = await currentUser.ObtenerHuellaSelloDeLaSesionAsync();
            if (!EvidenciaInbound.EsHuellaSha256(sello)) return Result.Exito(0);
            aplicables = aplicables.Where(v => v.Id == request.VeredictoId && v.Tipo == TipoVeredictoInbound.Validado
                && v.RegistradoPorUsuarioId == usuarioId && v.SelloAutorSha256 == sello);
        }
        var candidatos = aplicables
            .OrderBy(v => v.RegistradoEnUtc).ThenBy(v => v.Id);

        // Con más candidatos que el tope, cada lectura de quien llama empieza el tope más allá que la anterior y da la vuelta:
        // los que no pueden aplicarse y siguen en ventana porque su error puede ser pasajero (la autorización de hoy, un
        // original que ya no se lista, D-12 de quien materializa) no ocupan siempre las mismas plazas. Con candidatos estables,
        // ceil(total / tope) lecturas seguidas los prueban todos, cada cuánto se lea: el desplazamiento no sale del reloj, que
        // con lecturas periódicas podía repetir siempre el mismo punto, sino de un contador por usuario en este proceso.
        var total = await candidatos.CountAsync(cancellationToken);
        var inicio = total <= MaximoPorLlamada ? 0 : SiguienteInicio(usuarioId, total);
        var vencidos = await candidatos.Skip(inicio).Take(MaximoPorLlamada).ToListAsync(cancellationToken);
        if (vencidos.Count < MaximoPorLlamada && inicio > 0)
            vencidos.AddRange(await candidatos.Take(Math.Min(inicio, MaximoPorLlamada - vencidos.Count)).ToListAsync(cancellationToken));

        // El pedido ocupa la primera plaza del mismo tope.
        if (request.VeredictoId is { } pedidoId
            && await candidatos.FirstOrDefaultAsync(v => v.Id == pedidoId, cancellationToken) is { } pedido)
            vencidos = [pedido, .. vencidos.Where(v => v.Id != pedidoId).Take(MaximoPorLlamada - 1)];

        var materializados = 0;
        ExceptionDispatchInfo? primerFallo = null;
        foreach (var veredicto in vencidos)
        {
            Result<Guid> resultado;
            try
            {
                resultado = await registrar.Handle(RegistroDe(veredicto), cancellationToken);
            }
            catch (Exception error) when (EsDelAlmacen(error))
            {
                // Los demás se prueban igual, y al acabar se lanza el primer fallo: quien llama y la telemetría siguen viéndolo,
                // sea de un archivo o del almacén entero. No se descarta: puede ser pasajero y descartar no tiene vuelta atrás.
                primerFallo ??= ExceptionDispatchInfo.Capture(error);
                descarteCambios.DescartarCambiosPendientes();
                logger.LogError("No se pudo leer o copiar el archivo del veredicto Inbound {VeredictoId}. {Diagnostico}",
                    veredicto.Id, DiagnosticoExcepcion.Describir(error));
                continue;
            }
            if (resultado.EsExitoso)
            {
                materializados++;
                continue;
            }

            // Solo se descarta lo definitivo. Lo que puede ser pasajero (la cartera o la autorización de hoy, que responden
            // «no encontrado», el plazo según los relojes, la impersonación) deja el veredicto en ventana para la siguiente.
            if (EsDefinitivo(resultado.Error, deQuienLlama: veredicto.RegistradoPorUsuarioId == usuarioId))
                await DescartarAsync(veredicto.Id, resultado.Error, cancellationToken);
            else if (request.SoloElPedido)
                logger.LogInformation("El veredicto Inbound {VeredictoId} sigue en ventana: {Motivo}.", veredicto.Id, resultado.Error.Codigo);
        }

        primerFallo?.Throw();
        return Result.Exito(materializados);
    }

    internal static RegistrarEvidenciaInboundCommand RegistroDe(VeredictoInbound veredicto) => new(
        veredicto.ContratoAccesoId, veredicto.DocumentoOrigenId, veredicto.TipoDocumentoId, Conclusion: null,
        new FechasDocumentoVistas(veredicto.FechaEmisionVista, veredicto.FechaVencimientoVista),
        veredicto.Tipo == TipoVeredictoInbound.Rechazado && veredicto.CausaRechazo is { } causa
            ? new RechazoInicialEvidenciaInbound(causa, veredicto.MotivoRechazo ?? string.Empty) : null,
        veredicto.Id);

    // Lo que lanza el almacén al leer o copiar. Lo demás (la base, la cancelación, el presupuesto de memoria agotado) corta
    // el bucle en el acto.
    internal static bool EsDelAlmacen(Exception error) =>
        error is InvalidDataException or CryptographicException or IOException or UnauthorizedAccessException;

    // El original o su par cambiaron de forma que este veredicto ya no puede aplicarse nunca. D-12 se comprueba con quien
    // materializa: si subió él la versión, el veredicto de otro Gestor CAE no se descarta, queda para quien lo dio o para
    // otro Gestor CAE con el contrato en su cartera.
    internal static bool EsDefinitivo(Error error, bool deQuienLlama) =>
        error == EvidenciaInboundErrores.YaRegistrada
        || error == VeredictoInboundErrores.NoAplicable
        || error == VeredictoInboundErrores.OriginalCambiado
        || error == VeredictoInboundErrores.OriginalRetirado
        || error.Codigo == ConcurrenciaOptimista.CodigoConflicto
        || error == EvidenciaInboundErrores.TipoNoEncontrado
        || error == EvidenciaInboundErrores.OriginalSinArchivo
        || (deQuienLlama && error == EvidenciaInboundErrores.ValidaLoQueSubio)
        || error == EvidenciaInboundErrores.FaltaConclusion
        || error == EvidenciaInboundErrores.CertificadoSinTipoPropio
        || error == EvidenciaInboundErrores.CertificadoSinTipoDeOrigen
        || error == EvidenciaInboundErrores.SoloConclusionNoAdmitida;

    private async Task DescartarAsync(Guid veredictoId, Error motivo, CancellationToken cancellationToken)
    {
        // Sin releer: si el registro ya rastrea el veredicto, lleva la marca de ausencia con la que se decidió descartar.
        var veredicto = await veredictos.ObtenerPorIdAsync(veredictoId, cancellationToken);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        if (veredicto is not { Estado: EstadoVeredictoInbound.EnVentana } || !veredicto.PasadaLaVentana(ahora)
            || !await LecturaInboundAutoridad.PuedeLeerAsync(veredicto.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken))
            return;

        // La respuesta de retirada por sí sola no acredita desde cuándo falta el original.
        // La marca rastreada es también el token de concurrencia del guardado.
        if (motivo == VeredictoInboundErrores.OriginalRetirado
            && (veredicto.AusenciaConfirmadaDesdeUtc is not { } desde
                || desde > ahora - RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal))
            return;

        veredicto.Descartar(ahora);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (VeredictoInboundErrores.LoCambioOtraVia(excepcion, veredictoId))
        {
            // Otra lectura ya cerró este veredicto, o el original reapareció y cambió la marca: sigue como esté.
            descarteCambios.DescartarCambiosPendientes();
            return;
        }
        logger.LogWarning("Veredicto Inbound {VeredictoId} descartado sin efectos: {Motivo}.", veredictoId, motivo.Codigo);
    }
}
