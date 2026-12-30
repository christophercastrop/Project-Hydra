using System.Data.Common;
using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

public enum AccionRevalidacionInbound { Validar = 1, Rechazar, Deshacer, Confirmar, DescartarObsoleta, RecuperarPendiente }

[AreaDelEncargo("ContratosAcceso")]
public sealed record DecidirRevalidacionInboundCommand(Guid ContratoAccesoId, Guid DocumentoOrigenId,
    RevalidacionPendienteInboundDto? NivelVisto, AccionRevalidacionInbound Accion,
    Guid? DecisionId = null, RechazoInicialEvidenciaInbound? Rechazo = null,
    Guid? RevalidacionObsoletaId = null) : ICommand<Guid>, IComandoInbound
{
    [System.Text.Json.Serialization.JsonIgnore]
    public NumeroIdentidadVisto? IdentidadVista { get; init; }
}

public sealed class DecidirRevalidacionInboundCommandHandler(
    IAutorizacionInbound autorizacionInbound, IContratosAccesoQueryContext contratos,
    IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser, IActorAuditoria actorAuditoria,
    IRevalidacionInboundRepository repositorio, IPlantillasRequisitosQueryContext plantillas,
    ITiposDocumentoQueryContext tipos, IEvidenciasInboundQueryContext evidencias,
    ILectorDocumentosInbound lector, IAlmacenOriginalesInbound almacen,
    ISerializacionFechasDocumentoOriginal serializacion, IUnitOfWork unidad,
    IDescarteCambiosPendientes descarte, TimeProvider reloj, ITransaccionDeComando transaccion,
    IInvalidadorAlcance? invalidador = null)
    : IRequestHandler<DecidirRevalidacionInboundCommand, Result<Guid>>
{
    private static Result<Guid> Oculto() => Result.Fallo<Guid>(VeredictoInboundErrores.NoEncontrado);
    private static Result<Guid> Obsoleto() => Result.Fallo<Guid>(VeredictoInboundErrores.NoAplicable);

    public async Task<Result<Guid>> Handle(DecidirRevalidacionInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);
        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId
            || !await AutorizadoAsync(request.ContratoAccesoId, usuarioId, cancellationToken)
            || request.NivelVisto is null && (request.Accion != AccionRevalidacionInbound.DescartarObsoleta
                || request.RevalidacionObsoletaId is null))
            return Oculto();

        var visto = request.NivelVisto;
        var solicitud = await repositorio.ParaDecisionAsync(request.ContratoAccesoId,
            visto?.RevalidacionId ?? request.RevalidacionObsoletaId!.Value, cancellationToken);
        if (solicitud is null || solicitud.DocumentoOrigenId != request.DocumentoOrigenId
            || visto is not null && (solicitud.RequisitoId != visto.RequisitoId || solicitud.RevisionId != visto.RevisionId
            || solicitud.VersionEvidencia != visto.VersionEvidencia))
            return Oculto();

        var anterior = solicitud.Decisiones.SingleOrDefault(d => d.Id == request.DecisionId);
        if (!Enum.IsDefined(request.Accion)
            || (request.Accion == AccionRevalidacionInbound.RecuperarPendiente) != (visto?.RecuperarEnParticipacionId is not null)
            || (request.Accion is AccionRevalidacionInbound.Deshacer or AccionRevalidacionInbound.Confirmar
                or AccionRevalidacionInbound.DescartarObsoleta) != request.DecisionId.HasValue
            || (request.Accion == AccionRevalidacionInbound.Rechazar) != (request.Rechazo is not null)
            || request.Rechazo is { } rechazo && (!Enum.IsDefined(rechazo.Causa) || string.IsNullOrWhiteSpace(rechazo.Motivo)
                || rechazo.Motivo.Length > VeredictoInbound.LongitudMaximaMotivoRechazo))
            return Obsoleto();
        if (request.DecisionId.HasValue && (anterior is null
            || request.Accion == AccionRevalidacionInbound.Deshacer && anterior.RegistradoPorUsuarioId != usuarioId))
            return Oculto();
        if (!await AdmiteAccionAsync(request, cancellationToken))
            return Oculto();

        try
        {
            if (request.Accion == AccionRevalidacionInbound.Deshacer)
            {
                var ahora = reloj.GetUtcNow().UtcDateTime;
                if (anterior!.Estado != EstadoVeredictoInbound.EnVentana || ahora < anterior.RegistradoEnUtc || ahora > anterior.EfectivoDesdeUtc)
                    return Result.Fallo<Guid>(VeredictoInboundErrores.PlazoPasado);
                return await CerrarSinOriginalAsync(solicitud, anterior.Id, usuarioId, true, cancellationToken);
            }

            if (anterior is not null && anterior.Estado != EstadoVeredictoInbound.EnVentana)
                return Obsoleto();
            if (anterior is not null && reloj.GetUtcNow().UtcDateTime <= anterior.EfectivoDesdeUtc)
                return Result.Fallo<Guid>(VeredictoInboundErrores.EnPlazo);
            if (request.Accion == AccionRevalidacionInbound.DescartarObsoleta)
            {
                // Una pérdida de autorización, una baja temporal o un fallo de lectura nunca prueban obsolescencia.
                var sustituida = await plantillas.PlantillasRequisitos.SelectMany(p => p.Requisitos)
                    .AnyAsync(r => r.Id == solicitud.RequisitoId && r.VersionTambienExistentes != null
                        && r.VersionTambienExistentes != solicitud.RevisionId, cancellationToken)
                    || await evidencias.EvidenciasInbound.AnyAsync(e => e.Id == solicitud.EvidenciaId
                        && e.ContratoAccesoId == solicitud.ContratoAccesoId && e.TenantOrigenId == solicitud.TenantOrigenId
                        && e.Version != solicitud.VersionEvidencia, cancellationToken);
                if (!await AutorizadoAsync(request.ContratoAccesoId, usuarioId, cancellationToken))
                    return Obsoleto();
                if (!sustituida)
                    return visto is null ? Obsoleto() : await ConOriginalAsync(request, solicitud, usuarioId, anterior, cancellationToken);
                return await CerrarSinOriginalAsync(solicitud, anterior!.Id, usuarioId, false, cancellationToken);
            }
            if (anterior is null && solicitud.Decisiones.Any(d => d.Estado == EstadoVeredictoInbound.Materializado
                || d.Estado == EstadoVeredictoInbound.EnVentana && request.Accion != AccionRevalidacionInbound.RecuperarPendiente))
                return Obsoleto();

            return await ConOriginalAsync(request, solicitud, usuarioId, anterior, cancellationToken);
        }
        catch (DbUpdateException error) when (error is DbUpdateConcurrencyException ||
            error.InnerException is DbException { SqlState: "23514" } guarda &&
            guarda.Data[VeredictoInboundErrores.ClaveRestriccion] is "TR_DecisionRevalidacion_Cierre" or "TR_Revalidacion_Evidencia" or "TR_Revalidacion_Revision" ||
            error.InnerException is DbException { SqlState: "23505" } unica &&
            unica.Data[VeredictoInboundErrores.ClaveRestriccion] is "IX_DecisionRevalidacion_Unica" or "IX_Revalidacion_Cobertura")
        {
            descarte.DescartarCambiosPendientes();
            if (request.Accion == AccionRevalidacionInbound.Deshacer &&
                error.InnerException?.Data[VeredictoInboundErrores.ClaveRestriccion] is "TR_DecisionRevalidacion_Cierre")
                return Result.Fallo<Guid>(VeredictoInboundErrores.PlazoPasado);
            return Obsoleto();
        }
    }

    private async Task<Result<Guid>> CerrarSinOriginalAsync(RevalidacionRequisitoInbound solicitud, Guid decisionId,
        Guid usuarioId, bool deshacer, CancellationToken ct)
    {
        var contrato = solicitud.ContratoAccesoId;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async token =>
        {
            if (!await AutorizadoAsync(contrato, usuarioId, token))
                return Oculto();
            var actual = await repositorio.ParaDecisionAsync(contrato, solicitud.Id, token);
            var decision = actual?.Decisiones.SingleOrDefault(d => d.Id == decisionId);
            if (decision is not { Estado: EstadoVeredictoInbound.EnVentana })
                return Obsoleto();
            var ahora = reloj.GetUtcNow().UtcDateTime;
            if (deshacer)
            {
                if (decision.RegistradoPorUsuarioId != usuarioId || ahora < decision.RegistradoEnUtc || ahora > decision.EfectivoDesdeUtc)
                    return Result.Fallo<Guid>(VeredictoInboundErrores.PlazoPasado);
                decision.Deshacer(usuarioId, ahora);
            }
            else
                decision.Descartar(usuarioId, ahora);
            await unidad.SaveChangesAsync(token);
            return await AutorizadoAsync(contrato, usuarioId, token) ? Result.Exito(decisionId) : Oculto();
        }, ct);
        return resultado.EsExitoso ? Result.Exito(decisionId) : Result.Fallo<Guid>(resultado.Error);
    }

    // Con el Centro dado de baja se termina una decisión anterior, pero no se abre otra (RecepcionDelCentro).
    private async Task<bool> AdmiteAccionAsync(DecidirRevalidacionInboundCommand request, CancellationToken ct) =>
        request.Accion is AccionRevalidacionInbound.Confirmar or AccionRevalidacionInbound.Deshacer or AccionRevalidacionInbound.DescartarObsoleta
        || await RecepcionDelCentro.AbiertaAsync(request.ContratoAccesoId, contratos, ct);

    private async Task<bool> AutorizadoAsync(Guid contratoId, Guid usuarioId, CancellationToken ct)
    {
        (invalidador ?? alcanceDatos as IInvalidadorAlcance)?.Invalidar();
        return await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            && await currentUser.ObtenerUsuarioActualIdAsync() == usuarioId
            && !await GuardaD12.HayImpersonacionAsync(actorAuditoria)
            && (await actorAuditoria.ObtenerAsync()).ActorRealUsuarioId == usuarioId
            && await LecturaInboundAutoridad.PuedeLeerAsync(contratoId, contratos, alcanceDatos, currentUser, ct);
    }

    private async Task<Result<Guid>> ConOriginalAsync(DecidirRevalidacionInboundCommand request,
        RevalidacionRequisitoInbound s, Guid usuarioId, DecisionRevalidacionInbound? anterior, CancellationToken ct)
    {
        var contrato = s.ContratoAccesoId;
        var documento = s.DocumentoOrigenId;
        if (request.NivelVisto is null)
            return Oculto();
        if (await lector.AutorizacionDelContratoAsync(contrato, ct) is not { VigenteHoy: true })
            return Oculto();
        var visibles = await lector.DocumentosAutorizadosAsync(contrato, ct);
        if (visibles.Where(d => d.DocumentoId == documento).ToArray() is not [var visible] || visible.SoloConclusionAptitud)
            return Oculto();
        var aprueba = request.Accion == AccionRevalidacionInbound.Validar ||
            request.Accion == AccionRevalidacionInbound.Confirmar && anterior?.Tipo == TipoVeredictoInbound.Validado;
        if (aprueba && visible.SubidoPorQuienLee)
            return Result.Fallo<Guid>(EvidenciaInboundErrores.ValidaLoQueSubio);
        if (!await VigenteAsync(request.NivelVisto, s, visible, DiaDeNegocio.Hoy(reloj), anterior?.Id, ct))
            return Obsoleto();
        var archivo = await lector.ArchivoAutorizadoAsync(contrato, documento, ct);
        if (archivo is null || archivo.SoloConclusionAptitud || !OriginalesInbound.EsDelTenantDelContrato(archivo, s.TenantOrigenId))
            return Oculto();
        string huella;
        try
        {
            var bytes = await OriginalesInbound.LeerAsync(almacen, archivo, ct);
            huella = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch (Exception error) when (AperturaDeArchivo.NoLlegoAAbrirse(error))
        {
            return Result.Fallo<Guid>(EvidenciaInboundErrores.OriginalSinArchivo);
        }
        if (huella != s.HuellaSha256)
            return Result.Fallo<Guid>(VeredictoInboundErrores.OriginalCambiado);

        async Task<Result<Guid>> GuardarAsync(Guid id, CancellationToken token)
        {
            await unidad.SaveChangesAsync(token);
            // La transacción del original revierte también el guardado si se perdió la cartera.
            return await AutorizadoAsync(contrato, usuarioId, token) ? Result.Exito(id) : Oculto();
        }

        return await serializacion.EjecutarAsync<Result<Guid>>(contrato, documento, archivo.ArchivoUrl,
            async token => await AutorizadoAsync(contrato, usuarioId, token) && await AdmiteAccionAsync(request, token) ? null : Oculto(),
            async (original, bloqueo, token) =>
            {
                if (original is null || bloqueo is not { ArchivoCoincide: true } || !bloqueo.CoincidenCon(original))
                    return Oculto();
                if (original.SubidoPorQuienLee && aprueba)
                    return Result.Fallo<Guid>(EvidenciaInboundErrores.ValidaLoQueSubio);

                if (request.Accion is AccionRevalidacionInbound.Validar or AccionRevalidacionInbound.Confirmar
                    && !await serializacion.CotejarNumeroVistoAsync(request.IdentidadVista, s.TenantOrigenId,
                        contrato, visible.TrabajadorId, original, token, [visible]))
                    return Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));

                var hoy = DiaDeNegocio.Hoy(reloj);
                if (!await repositorio.BloquearAjustesAsync(contrato, token)
                    || !await VigenteAsync(request.NivelVisto, s, original, hoy, anterior?.Id, token)
                    || !await AutorizadoAsync(contrato, usuarioId, token) || DiaDeNegocio.Hoy(reloj) != hoy)
                    return Obsoleto();
                if (request.Accion == AccionRevalidacionInbound.RecuperarPendiente)
                {
                    // Nunca trasladar el veredicto ni su ventana a una Participación distinta.
                    var actual = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
                        .SingleOrDefaultAsync(c => c.Id == contrato && c.TenantContratistaId == s.TenantOrigenId, token);
                    var participacion = actual?.ParticipacionVigenteDe(s.TenantOrigenId, hoy);
                    var evidencia = await evidencias.EvidenciasInbound.AsNoTracking()
                        .SingleOrDefaultAsync(e => e.Id == s.EvidenciaId && e.Version == s.VersionEvidencia, token);
                    var tipoActual = await tipos.TiposDocumento.AsNoTracking().SingleOrDefaultAsync(t => t.Id == s.TipoDocumentoId, token);
                    if (participacion is not { EstaActiva: true } || participacion.Id != request.NivelVisto.RecuperarEnParticipacionId
                        || participacion.Id == s.ParticipacionId || evidencia is null || tipoActual is not { Archivado: false, RevelaSalud: false }
                        || !await AutorizadoAsync(contrato, usuarioId, token))
                        return Obsoleto();
                    var instante = reloj.GetUtcNow().UtcDateTime;
                    if (DiaDeNegocio.De(instante) != hoy || instante < s.SolicitadaEnUtc)
                        return Obsoleto();
                    var recuperada = RevalidacionRequisitoInbound.Solicitar(s.RequisitoId, s.RevisionId, participacion,
                        evidencia, tipoActual, usuarioId, instante);
                    repositorio.Agregar(recuperada);
                    return await GuardarAsync(recuperada.Id, token);
                }
                var nivel = request.NivelVisto.HuellaNivel();
                if (request.Accion == AccionRevalidacionInbound.DescartarObsoleta)
                {
                    if (anterior is null || anterior.HuellaNivelSha256 == nivel)
                        return Obsoleto();
                    anterior.Descartar(usuarioId, reloj.GetUtcNow().UtcDateTime);
                    return await GuardarAsync(anterior.Id, token);
                }
                if (anterior is not null && anterior.HuellaNivelSha256 != nivel)
                    return Obsoleto();
                var lectura = new RevalidacionRequisitoInbound.Lectura(s.Id, s.RevisionId, s.VersionEvidencia,
                    new(contrato, s.TenantOrigenId, documento, huella, s.TipoDocumentoId, original.FechaEmision, original.FechaVencimiento),
                    usuarioId, original.SubidoPorQuienLee, nivel);
                var ahora = reloj.GetUtcNow().UtcDateTime;
                if (ahora < s.SolicitadaEnUtc || s.Decisiones.Any(d => d.CerradaEnUtc > ahora))
                    return Obsoleto();
                if (anterior is null)
                {
                    var tipo = request.Rechazo is null ? TipoVeredictoInbound.Validado : TipoVeredictoInbound.Rechazado;
                    var nueva = s.Decidir(lectura, usuarioId, ahora, tipo, request.Rechazo?.Causa, request.Rechazo?.Motivo);
                    return await GuardarAsync(nueva.Id, token);
                }
                s.Materializar(anterior.Id, lectura, usuarioId, ahora);
                return await GuardarAsync(anterior.Id, token);
            }, ct);
    }

    private async Task<bool> VigenteAsync(RevalidacionPendienteInboundDto visto, RevalidacionRequisitoInbound s,
        DocumentoInboundDto original, DateOnly hoy, Guid? decisionId, CancellationToken ct)
    {
        var legibles = await LecturaInboundAutoridad.LegiblesAsync(contratos.ContratosAcceso
            .Where(c => c.Id == s.ContratoAccesoId && c.TenantContratistaId == s.TenantOrigenId), alcanceDatos, currentUser, ct);
        var versiones = await legibles.ToDictionaryAsync(c => c.Id, c => c.Version, ct);
        var conclusiones = await evidencias.EvidenciasInbound.Where(e => e.ContratoAccesoId == s.ContratoAccesoId
                && e.TenantOrigenId == s.TenantOrigenId && e.TrabajadorOrigenId == original.TrabajadorId && e.SoloConclusionAptitud)
            .Select(e => e.TipoDocumentoId).Distinct().ToListAsync(ct);
        var niveles = await RevalidacionesEnCola.LeerAsync(legibles, versiones,
            new Dictionary<Guid, IReadOnlyList<DocumentoInboundDto>> { [s.ContratoAccesoId] = [original] },
            contratos, plantillas, tipos, evidencias, await CatalogoValidacionInbound.LeerAsync(tipos, ct),
            conclusiones.Select(t => (s.ContratoAccesoId, s.TenantOrigenId, original.TrabajadorId, t)), hoy, ct,
            decisionId is { } decision ? [decision] : null);
        var actual = niveles.GetValueOrDefault((s.ContratoAccesoId, s.DocumentoOrigenId))?
            .SingleOrDefault(n => n.RevalidacionId == s.Id);
        return actual is not null && visto.Vigencias is not null && actual.Vigencias.SequenceEqual(visto.Vigencias)
            && actual == (visto with { Vigencias = actual.Vigencias });
    }
}
