using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Auditoria;

/// <inheritdoc cref="IRegistroAccesoDocumentoSensibleService"/>
public class RegistroAccesoDocumentoSensibleService(
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IActorAuditoria actorAuditoria,
    IRegistroAccesoDocumentoSensibleRepository repositorio,
    CaeManager.Application.Seguridad.Incidentes.ISenalesIncidenteSeguridad? senalesIncidente = null,
    ITenantActual? tenantActual = null)
    : IRegistroAccesoDocumentoSensibleService
{
    public async Task RegistrarSiSensibleAsync(
        Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default)
    {
        if (await RegistrarSinSenalAsync(documentoId, tipoAcceso, cancellationToken) is { } senal)
            await EmitirAsync(senal, cancellationToken);
    }

    public async Task RegistrarSiSensibleAsync(
        Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default)
    {
        if (await RegistrarSinSenalAsync(recursoId, tipoDocumentoId, tipoAcceso, cancellationToken) is { } senal)
            await EmitirAsync(senal, cancellationToken);
    }

    public async Task RegistrarDatoDeSaludAsync(
        Guid recursoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default)
    {
        if (await RegistrarAsync(recursoId, SensibilidadDocumental.CategoriaEspecialSalud, tipoAcceso, cancellationToken) is { } senal)
            await EmitirAsync(senal, cancellationToken);
    }

    public ILoteAccesosSensibles IniciarLote() => new LoteDeAccesos(this);

    /// <summary>
    /// Lo que ya consta registrado y falta anunciar a la señal de extracción masiva: quién y en qué Tenant activo. Se calcula
    /// al registrar, no al emitir, para que la identidad sea la del momento del acceso.
    /// </summary>
    private readonly record struct SenalPendiente(Guid ActorRealUsuarioId, Guid? TenantId);

    private async Task EmitirAsync(SenalPendiente senal, CancellationToken cancellationToken)
    {
        if (senalesIncidente is not null)
            await senalesIncidente.DocumentoSensibleAbiertoAsync(senal.ActorRealUsuarioId, senal.TenantId, cancellationToken);
    }

    /// <summary>
    /// Aperturas de un mismo paquete dentro de una transacción de varios guardados: cada una se registra al momento (la
    /// transacción las agrupa), pero la señal de extracción masiva —un contador en memoria que ningún rollback deshace— se
    /// retiene hasta <see cref="EmitirSenalesAsync"/>, que quien abrió el lote llama solo tras confirmar. Un lote por intento.
    /// </summary>
    private sealed class LoteDeAccesos(RegistroAccesoDocumentoSensibleService servicio) : ILoteAccesosSensibles
    {
        private readonly List<SenalPendiente> _pendientes = [];

        public async Task RegistrarSiSensibleAsync(
            Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default)
        {
            if (await servicio.RegistrarSinSenalAsync(documentoId, tipoAcceso, cancellationToken) is { } senal)
                _pendientes.Add(senal);
        }

        public async Task EmitirSenalesAsync(CancellationToken cancellationToken = default)
        {
            var pendientes = _pendientes.ToArray();
            _pendientes.Clear();
            foreach (var senal in pendientes)
                await servicio.EmitirAsync(senal, cancellationToken);
        }
    }

    private async Task<SenalPendiente?> RegistrarSinSenalAsync(
        Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken)
    {
        // Un solo roundtrip adicional: el TipoDocumentoId del Documento y, con
        // él, la Sensibilidad del catálogo — el punto único de consulta de
        // REC-132. Sin navegación EF (Documento no expone TipoDocumento como
        // navegación cargable aquí); dos consultas encadenadas, no un join,
        // porque el segundo paso solo hace falta cuando el primero resuelve.
        var tipoDocumentoId = await documentosContext.Documentos
            .Where(d => d.Id == documentoId)
            .Select(d => (Guid?)d.TipoDocumentoId)
            .FirstOrDefaultAsync(cancellationToken);

        // El Documento ya no se pudo resolver (baja física, caso raro fuera
        // de la retención ordinaria): no hay categoría que consultar, así que
        // se asume la más protectora en vez de omitir el registro — ver
        // RegistrarSiSensibleAsync en la interfaz.
        if (tipoDocumentoId is not { } id)
        {
            return await RegistrarAsync(documentoId, SensibilidadDocumental.CategoriaEspecialSalud, tipoAcceso, cancellationToken);
        }

        return await RegistrarSinSenalAsync(documentoId, id, tipoAcceso, cancellationToken);
    }

    private async Task<SenalPendiente?> RegistrarSinSenalAsync(
        Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken)
    {
        var sensibilidadResuelta = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.Id == tipoDocumentoId)
            .Select(t => (SensibilidadDocumental?)t.Sensibilidad)
            .FirstOrDefaultAsync(cancellationToken);

        // El TipoDocumento tampoco resuelve (catálogo editado entre medias,
        // caso raro): mismo criterio protector que el Documento no resuelto.
        var sensibilidad = sensibilidadResuelta ?? SensibilidadDocumental.CategoriaEspecialSalud;

        return await RegistrarAsync(recursoId, sensibilidad, tipoAcceso, cancellationToken);
    }

    private async Task<SenalPendiente?> RegistrarAsync(
        Guid recursoId, SensibilidadDocumental sensibilidad, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken)
    {
        // "Nunca registrar de más" (DEC-36): un documento sin datos
        // personales no genera fila.
        if (sensibilidad == SensibilidadDocumental.SinDatosPersonales)
            return null;

        var actor = await actorAuditoria.ObtenerAsync();

        var registro = new RegistroAccesoDocumentoSensible(
            recursoId,
            sensibilidad,
            tipoAcceso,
            actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId,
            actor.ActorRealUsuarioId,
            (TipoViaAccesoAuditoria)actor.Via,
            actor.ViaAccesoId,
            (TipoActorAuditoria)actor.ResolverTipoActor());

        // Falla en cerrado (DEC-36, REC-208): un acceso sensible que no queda
        // registrado no se sirve. El repositorio traduce el rechazo de la base
        // (Sesión Privilegiada que la función de registro no reconoce, conexión
        // sin privilegio) a false — Application no puede distinguirlo sin
        // conocer el proveedor de EF, ver IRegistroAccesoDocumentoSensibleRepository —,
        // y aquí se convierte en una excepción que corta la respuesta.
        if (!await repositorio.GuardarAsync(registro, cancellationToken))
            throw new AccesoDocumentoSensibleNoRegistradoException(recursoId);

        // Señal de extracción masiva (documentos sensibles abiertos o descargados por el
        // actor real), solo tras quedar registrado el acceso. Se devuelve en vez de emitirse aquí para que quien agrupa varios
        // registros en una transacción la emita solo tras confirmar.
        return actor.ActorRealUsuarioId is { } actorReal ? new SenalPendiente(actorReal, tenantActual?.TenantId) : null;
    }
}
