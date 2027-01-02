using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Comunicaciones.LecturaVega;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Comunicaciones.Commands.DetectarActualizacionDocumentoDesdeAdjunto;

/// <summary>
/// Flujo "Actualizar documentación desde conversación" (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md
/// § 12.7): mismo espíritu que DetectarCamposDocumentoCommand (solo sugiere,
/// el Gestor CAE conserva todos los campos editables — Issue #19), pero sobre
/// un adjunto de mensaje en vez de una subida manual, y sin conocer el
/// Ámbito de antemano (aquí se infiere del TipoDocumento detectado, acotado
/// a Trabajador/Empresa — los dos casos reales del mockup; Cliente/Vehículo/
/// Proyecto quedan fuera de este flujo, YAGNI). El envío del adjunto a un
/// proveedor de IA externo está detrás de <see cref="ExtraccionDocumentoAdjuntoOptions"/>,
/// apagado por defecto.
/// La detección requiere escritura porque el router guarda la auditoría y puede guardar
/// la extracción en caché. Crear o renovar el Documento exige otra acción explícita.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record DetectarActualizacionDocumentoDesdeAdjuntoCommand(Guid AdjuntoId)
    : ICommand<DeteccionActualizacionDocumentoDto>;

public record DeteccionActualizacionDocumentoDto(
    Guid AdjuntoId,
    Guid? TipoDocumentoId, string? TipoDocumentoNombre, AmbitoAplicacion? Ambito,
    Guid? TrabajadorId, string? TrabajadorNombre,
    Guid? EmpresaId, string? EmpresaNombre,
    DateOnly? FechaEmision, DateOnly? FechaVencimiento,
    int ConfianzaGeneral);

public class DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos, IFileStorageService almacenamiento,
    IDocumentAIRouterService router, IOptions<ExtraccionDocumentoAdjuntoOptions> opciones,
    ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    IInstruccionTratamientoIaService instruccionTratamientoIa, ITenantActual tenantActual,
    ICurrentUserService currentUserService, IPresupuestoMemoriaDocumentos presupuestoMemoria)
    : IRequestHandler<DetectarActualizacionDocumentoDesdeAdjuntoCommand, Result<DeteccionActualizacionDocumentoDto>>
{
    private const string TipoEsperadoDesconocido =
        "documento CAE recibido por correo o WhatsApp (tipo todavía no seleccionado por el gestor, infiérelo libremente del contenido)";

    public async Task<Result<DeteccionActualizacionDocumentoDto>> Handle(
        DetectarActualizacionDocumentoDesdeAdjuntoCommand request, CancellationToken cancellationToken)
    {
        var adjunto = await (
            from a in comunicacionesContext.AdjuntosMensaje
            join m in comunicacionesContext.Mensajes on a.MensajeId equals m.Id
            join c in comunicacionesContext.Conversaciones on m.ConversacionId equals c.Id
            where a.Id == request.AdjuntoId
            select new { a.Id, a.NombreArchivo, a.ArchivoUrl, c.ClienteId, c.EmpresaId, c.ConexionIntegracionId, m.Direccion, m.Remitente })
            .FirstOrDefaultAsync(cancellationToken);

        // Lee el contenido y devuelve lo que detecta en él: misma puerta que la
        // descarga (SEG-9, ASVS 4.0.3 V4.1.3 y V4.2.1), también con el paquete
        // documental que TALVEG adjunta al hilo (PaqueteDocumentalEnHilo).
        if (adjunto is null || !await AccesoATriage.AdjuntoAlcanzableAsync(alcanceDatos, currentUserService, adjunto.ClienteId, adjunto.EmpresaId, adjunto.ConexionIntegracionId, cancellationToken)
            || PaqueteDocumentalEnHilo.LoLleva(adjunto.Direccion, adjunto.Remitente)
                && !PaqueteDocumentalEnHilo.LoObtiene(await currentUserService.ObtenerRolEfectivoAsync()))
            return Result.Fallo<DeteccionActualizacionDocumentoDto>(Error.Crear("Adjunto.NoEncontrado", "No encontramos este adjunto."));

        // Nivel 0 (DEC-33, REC-035), por delante del kill-switch de
        // despliegue de abajo — ver el mismo gate en VerificacionIaDocumentoService.
        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return Result.Exito(SinDeteccion(adjunto.Id));

        // Apagado por defecto (ver ExtraccionDocumentoAdjuntoOptions): sin DPA
        // que cubra este tratamiento, el gestor rellena los campos a mano —
        // el resto del flujo (crear/renovar el Documento) funciona igual.
        if (!opciones.Value.Activa)
            return Result.Exito(SinDeteccion(adjunto.Id));

        // La lectura en sí (router, umbral y dueño por DNI o CIF) la comparte con la lectura en segundo plano de los
        // adjuntos de entrada (DN-K). Vuelve a comprobar las dos puertas de arriba: con el mismo resultado.
        var lector = new LectorVegaAdjunto(
            almacenamiento, presupuestoMemoria, router, opciones, instruccionTratamientoIa, tenantActual,
            tiposDocumentoContext, trabajadoresContext, empresasContext);
        // F-05 a demanda sigue sirviéndose de la caché documental, como antes de DN-K.
        var resultado = await lector.LeerAsync(
            adjunto.ArchivoUrl, adjunto.NombreArchivo, TipoEsperadoDesconocido, usarCache: true, cancellationToken);

        if (resultado.EsFallido)
            return Result.Fallo<DeteccionActualizacionDocumentoDto>(resultado.Error);

        if (resultado.Valor is not { } lectura)
            return Result.Exito(SinDeteccion(adjunto.Id));

        if (lectura.Confianza < LectorVegaAdjunto.UmbralConfianzaSugerencia)
            return Result.Exito(SinDeteccion(adjunto.Id) with { ConfianzaGeneral = lectura.Confianza });

        return Result.Exito(new DeteccionActualizacionDocumentoDto(
            adjunto.Id, lectura.TipoDocumentoId, lectura.TipoDocumentoNombre, lectura.Ambito,
            lectura.TrabajadorId, lectura.TrabajadorNombre, lectura.EmpresaId, lectura.EmpresaNombre,
            lectura.FechaEmision, lectura.FechaVencimiento, lectura.Confianza));
    }

    private static DeteccionActualizacionDocumentoDto SinDeteccion(Guid adjuntoId) =>
        new(adjuntoId, null, null, null, null, null, null, null, null, null, 0);
}