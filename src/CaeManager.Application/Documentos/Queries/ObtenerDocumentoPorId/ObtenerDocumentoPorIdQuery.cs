using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;

/// <param name="ExcluirCategoriaEspecialSalud">Un documento de salud responde como inexistente, igual que uno fuera de alcance.</param>
/// <param name="SoloGenerales">Lo mismo con uno específico (<see cref="Documento.Destinatario"/>). Lo usa la API pública.</param>
[AreaDelEncargo("Documentos")]
public record ObtenerDocumentoPorIdQuery(Guid Id, bool ExcluirCategoriaEspecialSalud = false, bool SoloGenerales = false) : IRequest<DocumentoDetalleDto?>;

/// <summary>
/// <paramref name="Version"/> viaja al formulario para volver en
/// <c>RenovarDocumentoCommand</c>: es lo que permite detectar que otra
/// persona renovó el documento mientras tanto (ver
/// <c>ClienteDetalleDto</c> para el mismo patrón en Cliente).
/// </summary>
public record DocumentoDetalleDto(
    Guid Id,
    AmbitoAplicacion Ambito,
    string PropietarioNombre,
    string TipoDocumentoNombre,
    bool TipoDocumentoAplicaVencimientoAutomatico,
    DateOnly FechaEmision,
    DateOnly? FechaVencimiento,
    EstadoVigenciaDocumento EstadoVigencia,
    string? ArchivoUrl,
    string? Comentarios,
    string? TipoDocumentoDescripcion,
    string? TipoDocumentoCriteriosValidacion,
    string? TipoDocumentoSeSolicitaA,
    string? TipoDocumentoObservaciones,
    Guid Version,
    PerfilDocumentoOficial TipoDocumentoPerfilDocumentoOficial,
    Guid? EmpresaId,
    // Titular de un documento de Trabajador: Documento 360 abre con él la reclamación
    // existente (DrawerReclamacionLote). Opcional y al final: ningún productor cambia.
    Guid? TrabajadorId = null,
    // Nombre canónico para descargar/enviar/exportar (NombreArchivoDocumento.Suelto):
    // calculado aquí, donde se conocen propietario, tipo y coincidencias del mismo día.
    string NombreArchivoDescarga = "",
    // Historial (D8 del diseño del documento efectivo): un enlace a un Id que otro documento sustituyó resuelve aquí,
    // con el Id del que lo sustituyó, para que la pantalla diga «sustituido por…» y lleve al vigente. Nulos si el
    // documento sigue en uso. Opcionales y al final: ningún productor cambia.
    Guid? SustitutoId = null,
    DateTime? SustituidoEn = null,
    // Solo en tipos con vencimiento automático: la fecha del documento, si no es la calculada. La ficha la
    // precarga para poder corregirla o vaciarla.
    DateOnly? FechaVencimientoPropia = null,
    // TipoDocumento.SoloConclusionAptitud: al renovar, el formulario muestra el aviso del certificado de aptitud.
    bool TipoDocumentoSoloConclusionAptitud = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DestinoEspecifico { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string NombreEnPantalla => TipoDocumentoNombre + DestinoEspecifico;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool LecturaDePortal { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? HuellaFirma { get; init; }
}

public class ObtenerDocumentoPorIdQueryHandler(IDocumentosQueryContext documentosContext, IEmpresasQueryContext empresasContext, IProyectosQueryContext proyectosContext, ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext, IVehiculosQueryContext vehiculosContext, IAlcanceDatosService alcanceDatos,
    NombresDestinatariosDocumento? nombresDestinatarios = null)
    : IRequestHandler<ObtenerDocumentoPorIdQuery, DocumentoDetalleDto?>, IVisibilidadFichaDeAuditoria
{
    string IVisibilidadFichaDeAuditoria.EntidadTipo => "Documento";

    Task<bool> IVisibilidadFichaDeAuditoria.EsVisibleAsync(Guid entidadId, CancellationToken cancellationToken) =>
        alcanceDatos.DocumentoLegibleAsync(entidadId, documentosContext, proyectosContext, cancellationToken);

    public async Task<DocumentoDetalleDto?> Handle(ObtenerDocumentoPorIdQuery request, CancellationToken cancellationToken)
    {
        var documento = await documentosContext.Documentos
            .Where(d => d.Id == request.Id)
            .Select(d => new
            {
                d.Id,
                d.TrabajadorId,
                d.ClienteId,
                d.EmpresaId,
                d.VehiculoId,
                d.ProyectoId,
                d.TipoDocumentoId,
                d.FechaEmision,
                d.FechaVencimiento,
                d.EstadoVigencia,
                d.ArchivoUrl,
                d.Comentarios,
                d.Version,
                d.CreadoEnUtc,
                d.SustituidoPorDocumentoId,
                d.SustituidoEnUtc,
                d.DestinatarioTenantTceId,
                d.DestinatarioCentroTceId
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (documento is null || (request.SoloGenerales && documento.DestinatarioTenantTceId is not null)) return null;

        var visible = await alcanceDatos.DocumentoLegibleAsync(
            documento.Id, documento.TrabajadorId, documento.ClienteId, documento.VehiculoId, documento.ProyectoId, documento.EmpresaId,
            documento.DestinatarioTenantTceId is not null, proyectosContext, cancellationToken);

        if (!visible) return null;

        var tipoDocumento = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.Id == documento.TipoDocumentoId)
            .Select(t => new
            {
                t.Nombre,
                t.AplicaVencimientoAutomatico,
                t.VigenciaMeses,
                t.Descripcion,
                t.CriteriosValidacion,
                t.SeSolicitaA,
                t.Observaciones,
                t.PerfilDocumentoOficial,
                t.Sensibilidad,
                t.SoloConclusionAptitud
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (tipoDocumento is null) return null;
        if (request.ExcluirCategoriaEspecialSalud && tipoDocumento.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud) return null;

        var (ambito, propietarioNombre) = documento.TrabajadorId is not null
            ? (AmbitoAplicacion.Trabajador, await trabajadoresContext.Trabajadores
                .Where(t => t.Id == documento.TrabajadorId)
                .Select(t => t.Nombre + " " + t.Apellidos)
                .FirstOrDefaultAsync(cancellationToken))
            : documento.ClienteId is not null
                // Documento.ClienteId ya apunta a Empresas (F3).
                ? (AmbitoAplicacion.Cliente, await empresasContext.Empresas
                    .Where(e => e.Id == documento.ClienteId)
                    .Select(e => e.RazonSocial)
                    .FirstOrDefaultAsync(cancellationToken))
                : documento.VehiculoId is not null
                    ? (AmbitoAplicacion.Vehiculo, await vehiculosContext.Vehiculos
                        .Where(v => v.Id == documento.VehiculoId)
                        .Select(v => v.Nombre + " (" + v.NumeroPlaca + ")")
                        .FirstOrDefaultAsync(cancellationToken))
                    : documento.ProyectoId is not null
                        ? (AmbitoAplicacion.Proyecto, await proyectosContext.Proyectos
                            .Where(p => p.Id == documento.ProyectoId)
                            .Select(p => p.Nombre)
                            .FirstAsync(cancellationToken))
                        : (AmbitoAplicacion.Empresa, await empresasContext.Empresas
                            .Where(e => e.Id == documento.EmpresaId)
                            .Select(e => e.RazonSocial)
                            .FirstOrDefaultAsync(cancellationToken));

        if (propietarioNombre is null) return null;

        var nombreEnArchivo = documento.TrabajadorId is not null
            ? await trabajadoresContext.Trabajadores
                .Where(t => t.Id == documento.TrabajadorId)
                .Select(t => t.Apellidos + " " + t.Nombre)
                .FirstAsync(cancellationToken)
            : propietarioNombre;

        // Coincidencias de mismo propietario, destinatario, tipo y emisión: la más antigua conserva el
        // nombre sin sufijo y las siguientes llevan _v2, _v3… de forma estable.
        // "Mismo tipo" = mismo tipo canónico de nombre de fichero (Aptitud médica y Reconocimiento
        // médico dan el mismo nombre aunque sean TipoDocumentoId distintos).
        var tiposDeAnteriores = await documentosContext.Documentos
            .Where(d => d.Id != documento.Id
                && d.FechaEmision == documento.FechaEmision
                && d.TrabajadorId == documento.TrabajadorId
                && d.ClienteId == documento.ClienteId
                && d.EmpresaId == documento.EmpresaId
                && d.VehiculoId == documento.VehiculoId
                && d.ProyectoId == documento.ProyectoId
                && d.DestinatarioTenantTceId == documento.DestinatarioTenantTceId
                && d.DestinatarioCentroTceId == documento.DestinatarioCentroTceId
                && (d.CreadoEnUtc < documento.CreadoEnUtc
                    || (d.CreadoEnUtc == documento.CreadoEnUtc && d.Id.CompareTo(documento.Id) < 0)))
            .Select(d => d.TipoDocumentoId)
            .ToListAsync(cancellationToken);
        var nombresDeTipos = tiposDeAnteriores.Count == 0
            ? new Dictionary<Guid, string>()
            : await tiposDocumentoContext.TiposDocumento.AsNoTracking()
                .Where(t => tiposDeAnteriores.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);
        var anteriores = tiposDeAnteriores.Count(id =>
            nombresDeTipos.TryGetValue(id, out var nombre) && NombreArchivoDocumento.MismoTipo(nombre, tipoDocumento.Nombre));

        var rotulos = await NombresDestinatariosDocumento.LeerAsync(
            nombresDestinatarios, documento.DestinatarioTenantTceId.HasValue, cancellationToken);
        return new DocumentoDetalleDto(
            documento.Id, ambito, propietarioNombre, tipoDocumento.Nombre,
            tipoDocumento.AplicaVencimientoAutomatico, documento.FechaEmision, documento.FechaVencimiento,
            documento.EstadoVigencia, documento.ArchivoUrl, documento.Comentarios,
            tipoDocumento.Descripcion, tipoDocumento.CriteriosValidacion, tipoDocumento.SeSolicitaA, tipoDocumento.Observaciones,
            documento.Version, tipoDocumento.PerfilDocumentoOficial, documento.EmpresaId, documento.TrabajadorId,
            NombreArchivoDocumento.Suelto(nombreEnArchivo, tipoDocumento.Nombre, documento.FechaEmision, anteriores + 1),
            documento.SustituidoPorDocumentoId, documento.SustituidoEnUtc,
            tipoDocumento.AplicaVencimientoAutomatico
                ? CalculadoraEstadoDocumento.FechaVencimientoPropia(
                    documento.FechaEmision, documento.FechaVencimiento, tipoDocumento.VigenciaMeses)
                : null,
            tipoDocumento.SoloConclusionAptitud)
        {
            DestinoEspecifico = rotulos.Sufijo(documento.DestinatarioTenantTceId, documento.DestinatarioCentroTceId),
            LecturaDePortal = !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken),
            // Después de autorizar: una firma concurrente no puede hacer salir el archivo anterior.
            HuellaFirma = await documentosContext.FirmasEnCampoDocumento
                .Where(f => f.DocumentoId == documento.Id)
                .OrderByDescending(f => f.FirmadoEnUtc).ThenByDescending(f => f.Id)
                .Select(f => f.HashSha256Pdf).FirstOrDefaultAsync(cancellationToken)
        };
    }
}
