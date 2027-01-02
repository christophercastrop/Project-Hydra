using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Empresas;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesDelDocumento;

/// <summary>
/// La sección «Plataformas CAE» de la vista rápida de un Documento (D-23, lienzo «Documentos · listado sin pestañas»): cada
/// acreditación del Documento en una Plataforma CAE, con su Cliente empresarial y su Centro, su estado y, solo para quien
/// gestiona el Centro del canal, el último motivo de rechazo y la dirección del portal.
///
/// <para>
/// Mismo alcance que las filas del listado agrupado por Plataforma CAE (<c>ObtenerDocumentosQuery.RepartirEnGruposAsync</c>):
/// el Documento tiene que ser legible (<see cref="DocumentoAlcanceExtensions.DocumentoLegibleAsync(IAlcanceDatosService, Guid, IDocumentosQueryContext, IProyectosQueryContext, CancellationToken)"/>),
/// solo cuentan los canales con Plataforma CAE de Centros visibles y con gestión CAE, y el motivo y la dirección se cortan con
/// <see cref="IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync"/>, que decide por el rol efectivo: el rol Cliente recibe la
/// lista vacía, así que ve el estado pero ni el motivo ni la dirección viajan en el DTO (decisión de Chris del 2026-11-12, opción B).
/// El motivo, además, solo lo reciben los roles que leen el historial de reclamaciones
/// (<c>SituacionDocumentosEnCentrosService.RolesQueLeenReclamaciones</c>): Consulta recibe el estado y la dirección, pero no el
/// motivo, que también guarda el de un rechazo anotado a mano (decisión de Chris del 2026-11-14). Es el mismo corte que
/// <c>ObtenerDocumentosQuery</c> y <c>ObtenerAcreditacionesPorProveedorQuery</c> (decisión del 2026-11-15; ver el comentario de
/// <c>SituacionDocumentosEnCentrosService.RolesQueLeenReclamaciones</c>).
/// D-3: solo cambia qué se muestra; cada Command del menú «Acreditación ▾» comprueba su propia autorización.
/// </para>
/// </summary>
[AreaDelEncargo("Documentos")]
public record ObtenerAcreditacionesDelDocumentoQuery(Guid DocumentoId) : IRequest<AcreditacionesDelDocumentoDto?>;

/// <param name="EstadoDocumental">El estado documental del Documento en TALVEG, para el panel «Gestionar acreditación…».</param>
/// <param name="Acreditaciones">Ordenadas por Plataforma CAE, Cliente empresarial y Centro.</param>
public record AcreditacionesDelDocumentoDto(EstadoDocumento EstadoDocumental, IReadOnlyList<AcreditacionDelDocumentoDto> Acreditaciones);

/// <param name="PlataformaCodigo">El código de la Plataforma CAE, para su logotipo (<c>LogoPlataforma</c>); null si no lo tiene.</param>
/// <param name="ClienteEmpresarialNombre">El Cliente empresarial del Centro del canal, no el Tenant propietario.</param>
/// <param name="UltimoMotivoRechazo">
/// El último motivo literal de rechazo, solo si está rechazada, el usuario gestiona el Centro del canal y su rol lee el historial
/// de reclamaciones: <c>null</c> para el rol Cliente y para Consulta (2026-11-14), con el mismo corte que
/// <c>AcreditacionEnGrupoDto.UltimoMotivoRechazo</c> del listado.
/// </param>
/// <param name="UrlAccesoCanal">
/// La dirección del portal del canal de ESTA acreditación, con el mismo corte que el motivo; la pantalla la normaliza y valida.
/// <c>null</c> también si la guardada puede llevar credenciales (<c>CredencialesEnUrl</c>).
/// </param>
/// <param name="UrlAccesoOculta">Hay una dirección guardada que no se devuelve por eso, con el mismo corte: la pantalla lo dice.</param>
public record AcreditacionDelDocumentoDto(Guid Id, Guid ProveedorId, string PlataformaNombre, string? PlataformaCodigo,
    string ClienteEmpresarialNombre, string CentroNombre, EstadoAcreditacion Estado, EstadoVigenciaEnPlataforma EstadoVigencia,
    string? UltimoMotivoRechazo, string? UrlAccesoCanal, bool UrlAccesoOculta = false, Guid Version = default)
{
    /// <summary>La misma regla que «Sin vigencia» en el listado: validada sin vigencia confirmada en la plataforma.</summary>
    public bool SinVigencia => Estado == EstadoAcreditacion.Aceptada && EstadoVigencia == EstadoVigenciaEnPlataforma.SinConfirmar;
}

public class ObtenerAcreditacionesDelDocumentoQueryHandler(
    IConfiguracionQueryContext configuracionContext, IDocumentosQueryContext documentosContext, IEmpresasQueryContext empresasContext,
    IProyectosQueryContext proyectosContext, ICentrosQueryContext centrosContext, IProveedoresPlataformaCaeQueryContext proveedoresContext,
    IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService)
    : IRequestHandler<ObtenerAcreditacionesDelDocumentoQuery, AcreditacionesDelDocumentoDto?>
{
    public async Task<AcreditacionesDelDocumentoDto?> Handle(ObtenerAcreditacionesDelDocumentoQuery request, CancellationToken cancellationToken)
    {
        // Fuera de alcance responde igual que inexistente: nada que pintar y ningún oráculo de existencia.
        if (!await alcanceDatos.DocumentoLegibleAsync(request.DocumentoId, documentosContext, proyectosContext, cancellationToken))
            return null;

        var documento = await documentosContext.Documentos
            .Where(d => d.Id == request.DocumentoId)
            .Select(d => new { d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento })
            .FirstOrDefaultAsync(cancellationToken);
        if (documento is null) return null;

        var parametros = await configuracionContext.LeerVigenciaAsync(null, cancellationToken);
        var estadoDocumental = CalculadoraEstadoDocumento.Calcular(documento.EstadoVigencia, documento.FechaVencimiento,
            DiaDeNegocio.Hoy(), parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(documento.TipoDocumentoId));

        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        var crudas = await (
            from acreditacion in documentosContext.AcreditacionesDocumentoPlataforma
            where acreditacion.DocumentoId == request.DocumentoId
            join canal in centrosContext.CanalesGestionDocumental on acreditacion.CanalGestionDocumentalId equals canal.Id
            join centro in centrosContext.Centros on canal.CentroId equals centro.Id
            where centrosVisibles == null || centrosVisibles.Contains(centro.Id)
            // P1-X2, como el listado agrupado: un Centro sin gestión CAE no genera trabajo de acreditación.
            where centro.GestionCae != ModalidadGestionCae.SinGestionCae
            // «Plataformas CAE»: solo los canales de una Plataforma CAE, como el agrupado por Plataforma CAE.
            where canal.ProveedorPlataformaCaeId != null
            select new
            {
                acreditacion.Id,
                acreditacion.Estado,
                acreditacion.EstadoVigencia,
                acreditacion.Version,
                ProveedorId = canal.ProveedorPlataformaCaeId!.Value,
                canal.UrlAcceso,
                CentroId = centro.Id,
                CentroNombre = centro.Nombre,
                ClienteEmpresarialId = centro.ClienteId
            }).ToListAsync(cancellationToken);
        if (crudas.Count == 0) return new AcreditacionesDelDocumentoDto(estadoDocumental, []);

        // El motivo y la dirección, solo en Centros que el usuario gestiona: lista vacía para el rol Cliente (fallo cerrado).
        // Se corta aquí y no en la pantalla: para quien no gestiona, el motivo ni se lee.
        var centrosGestion = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        bool Gestiona(Guid centroId) => centrosGestion == null || centrosGestion.Contains(centroId);

        // El motivo sale del historial de rechazos, donde también queda el de un rechazo anotado a mano: es de gestión, y lo
        // leen los mismos roles que el historial de reclamaciones (decisión 2026-11-14). Consulta ve el estado y la dirección
        // del portal, no el motivo; sin rol efectivo, tampoco.
        var leeMotivo = await SituacionDocumentosEnCentrosService.RolLeeTrazabilidadInternaAsync(currentUserService);
        bool VeMotivo(Guid centroId) => leeMotivo && Gestiona(centroId);

        var rechazadas = crudas.Where(c => c.Estado == EstadoAcreditacion.Rechazada && VeMotivo(c.CentroId)).Select(c => c.Id).ToList();
        var motivos = rechazadas.Count == 0
            ? new Dictionary<Guid, string>()
            : await documentosContext.RechazosAcreditacionDocumentoPlataforma
                .Where(r => rechazadas.Contains(r.AcreditacionId))
                .OrderByDescending(r => r.FechaUtc)
                .GroupBy(r => r.AcreditacionId)
                .Select(g => new { AcreditacionId = g.Key, Motivo = g.First().MotivoLiteral })
                .ToDictionaryAsync(x => x.AcreditacionId, x => x.Motivo, cancellationToken);

        var proveedorIds = crudas.Select(c => c.ProveedorId).Distinct().ToList();
        var proveedores = await proveedoresContext.ProveedoresPlataformaCae.Where(p => proveedorIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Nombre, p.Codigo })
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        var clienteEmpresarialIds = crudas.Select(c => c.ClienteEmpresarialId).Distinct().ToList();
        var clientesEmpresariales = await empresasContext.Empresas.Where(e => clienteEmpresarialIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        var acreditaciones = crudas
            .Select(c => new AcreditacionDelDocumentoDto(
                c.Id, c.ProveedorId,
                proveedores.TryGetValue(c.ProveedorId, out var proveedor) ? proveedor.Nombre : "—",
                proveedores.TryGetValue(c.ProveedorId, out var conCodigo) && !string.IsNullOrWhiteSpace(conCodigo.Codigo) ? conCodigo.Codigo : null,
                clientesEmpresariales.GetValueOrDefault(c.ClienteEmpresarialId, "—"), c.CentroNombre, c.Estado, c.EstadoVigencia,
                VeMotivo(c.CentroId) ? motivos.GetValueOrDefault(c.Id) : null,
                Gestiona(c.CentroId) ? CredencialesEnUrl.Visible(c.UrlAcceso) : null,
                Gestiona(c.CentroId) && CredencialesEnUrl.Contiene(c.UrlAcceso), c.Version))
            .OrderBy(a => a.PlataformaNombre, StringComparer.CurrentCulture)
            .ThenBy(a => a.ClienteEmpresarialNombre, StringComparer.CurrentCulture)
            .ThenBy(a => a.CentroNombre, StringComparer.CurrentCulture)
            .ThenBy(a => a.Id)
            .ToList();
        return new AcreditacionesDelDocumentoDto(estadoDocumental, acreditaciones);
    }
}
