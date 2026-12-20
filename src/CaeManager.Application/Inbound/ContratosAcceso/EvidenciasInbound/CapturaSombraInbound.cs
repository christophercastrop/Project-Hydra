using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

public interface IRegistroSombraInbound
{
    Task GuardarAsync(ObservacionSombraInbound propuesta, string referenciaAutorizada, CancellationToken ct);
}

public sealed class TenantsSombraInbound(Func<IReadOnlySet<Guid>> leer)
{
    public TenantsSombraInbound(IReadOnlySet<Guid> habilitados) : this(() => habilitados) { }
    public IReadOnlySet<Guid> Habilitados => leer();
}

/// <summary>Solo para la apertura de validación individual y antes de devolver el PDF al Gestor CAE.</summary>
public sealed class CapturaSombraInbound(
    TenantsSombraInbound tenants, IActorAuditoria auditoria, ICurrentUserService usuario,
    IAutorizacionInbound autorizacion, IAlcanceDatosService alcance, IContratosAccesoQueryContext contratos,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos,
    IEvidenciasInboundQueryContext evidencias, IVeredictosInboundQueryContext veredictos,
    ISerializacionFechasDocumentoOriginal serializacion, IRegistroSombraInbound registro, TimeProvider reloj,
    ILogger<CapturaSombraInbound>? logger = null)
{
    internal async Task<Guid?> UsuarioAutorizadoAsync(Guid contratoId, CancellationToken ct)
    {
        if (tenants.Habilitados.Count == 0 || await usuario.ObtenerUsuarioActualIdAsync() is not { } id
            || !await MismoActorAsync(id))
            return null;

        var tenant = await contratos.ContratosAcceso.Where(c => c.Id == contratoId)
            .Select(c => c.TenantId).SingleOrDefaultAsync(ct);
        return tenant != Guid.Empty && tenants.Habilitados.Contains(tenant) ? id : null;
    }

    internal async Task<bool> PuedeReabrirAsync(Guid contratoId, Guid id, CancellationToken ct)
    {
        (alcance as IInvalidadorAlcance)?.Invalidar();
        return await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            && await usuario.ObtenerUsuarioActualIdAsync() == id && await MismoActorAsync(id)
            && await LecturaInboundAutoridad.PuedeLeerAsync(contratoId, contratos, alcance, usuario, ct);
    }

    private async Task<bool> MismoActorAsync(Guid id)
    {
        var actor = await auditoria.ObtenerAsync();
        return id != Guid.Empty && actor.ActorRealUsuarioId == id
            && (actor.UsuarioSimuladoId is null || actor.UsuarioSimuladoId == id);
    }

    internal async Task<ResultadoAperturaSombra> RegistrarAsync(Guid usuarioId, Guid contratoId, ArchivoInboundDto archivo,
        LecturaOficialSombra? lectura, byte[] contenido, CancellationToken ct)
    {
        if (archivo.ArchivoUrl is not { } referencia || archivo.SoloConclusionAptitud)
            return ResultadoAperturaSombra.Entregar;

        var documentoId = archivo.DocumentoId;
        async Task<Result?> ComprobarAsync(CancellationToken dentro) =>
            await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, dentro)
            && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, dentro)
            && await usuario.ObtenerUsuarioActualIdAsync() == usuarioId && await MismoActorAsync(usuarioId)
            && await LecturaInboundAutoridad.PuedeLeerAsync(contratoId, contratos, alcance, usuario, dentro)
                ? null : Result.Fallo(EvidenciaInboundErrores.NoEncontrada);

        var midiendo = false;
        try
        {
            var resultado = await serializacion.EjecutarAsync<Result>(contratoId, documentoId, referencia, ComprobarAsync,
            async (listado, bloqueo, dentro) =>
            {
                if (listado is null || bloqueo is null || !bloqueo.ArchivoCoincide || !bloqueo.CoincidenCon(listado)
                    || listado.DocumentoId != documentoId)
                    return Result.Fallo(EvidenciaInboundErrores.NoEncontrada);
                if (listado.TrabajadorId is not null || listado.SubidoPorQuienLee || listado.SoloConclusionAptitud)
                    return Result.Exito();

                var contrato = await contratos.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
                    .SingleOrDefaultAsync(c => c.Id == contratoId, dentro);
                var ahora = reloj.GetUtcNow().UtcDateTime;
                var hoy = DiaDeNegocio.De(ahora);
                if (contrato is null || !tenants.Habilitados.Contains(contrato.TenantId)
                    || contrato.TenantContratistaId != archivo.TenantPropietarioId || !contrato.VigenteEn(hoy))
                    return Result.Fallo(EvidenciaInboundErrores.NoEncontrada);

                midiendo = true;
                // Incluso una decisión deshecha o una evidencia sustituida contaminaría la primera revisión.
                if (!contrato.Participaciones.Any(p => p.TenantContratistaId == archivo.TenantPropietarioId
                        && p.VigenteEn(hoy) && p.AdmiteSubida(listado.SubidoUtc))
                    || await veredictos.VeredictosInbound.AnyAsync(v => v.ContratoAccesoId == contratoId
                        && v.DocumentoOrigenId == documentoId, dentro)
                    || await evidencias.EvidenciasInbound.AnyAsync(e => e.ContratoAccesoId == contratoId
                        && e.DocumentoOrigenId == documentoId, dentro))
                    return Result.Exito();

                var catalogo = await CatalogoValidacionInbound.LeerAsync(tipos, dentro);
                if (catalogo.Resolver(listado) is null)
                    return Result.Exito();
                var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(contratos, plantillas, tipos,
                    contrato.CentroId, [contrato], hoy, false, dentro);
                var propuesta = CotejoOficialSombraInbound.Preparar(contrato.TenantId, contratoId, archivo.TenantPropietarioId,
                    listado, archivo, bloqueo, contenido, catalogo, exigencias, contrato.PaisEmpresaContratista, lectura, ahora);
                if (propuesta is not null && tenants.Habilitados.Contains(contrato.TenantId))
                    await registro.GuardarAsync(propuesta, referencia, dentro);
                return Result.Exito();
            }, ct);
            return resultado.EsExitoso ? ResultadoAperturaSombra.Entregar : ResultadoAperturaSombra.Denegar;
        }
        catch (Exception ex) when (midiendo && ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Una avería del cotejo no debe decidir el acceso. El handler reabre por X-1 y descarta
            // los bytes de este intento. No registrar excepciones con datos del original.
            logger?.LogWarning("No se pudo completar la medición en sombra de Inbound.");
            return await PuedeReabrirAsync(contratoId, usuarioId, ct) ? ResultadoAperturaSombra.Reabrir : ResultadoAperturaSombra.Denegar;
        }
    }
}

internal enum ResultadoAperturaSombra { Denegar, Entregar, Reabrir }
