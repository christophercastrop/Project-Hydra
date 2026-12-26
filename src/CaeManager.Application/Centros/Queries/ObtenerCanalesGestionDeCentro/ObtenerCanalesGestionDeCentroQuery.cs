using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;

/// <summary>
/// Respalda la pestaña "Plataforma" del Context Workspace y el bloque "Plataforma CAE" de la vista rápida de una Gestión. Devuelve los N
/// canales del Centro (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.6, Lote 0-E — antes era uno
/// solo), con el principal primero.
///
/// Deliberadamente NO proyecta Usuario/Contrasena (dato cifrado en reposo, ver
/// Project-Hydra-Negocio/tecnico/ARCHITECTURE.md — "el acceso a verlas está restringido por policy y queda
/// registrado en auditoría como acceso a dato sensible") — solo expone <see cref="CanalGestionResumenDto.TieneCredenciales"/>.
/// La lectura de Usuario/Contrasena vive aparte, en
/// <see cref="CaeManager.Application.Centros.Queries.ObtenerCredencialCanalGestion.ObtenerCredencialCanalGestionQuery"/>
/// (solo tras un clic explícito, con alcance de gestión, y cada lectura queda en la
/// auditoría como <c>AccesoDatoSensible</c> — decisión del propietario del 2026-09-23).
///
/// <see cref="CanalGestionResumenDto.UrlAcceso"/> y <see cref="CanalGestionResumenDto.Notas"/> solo viajan a quien gestiona
/// el Centro (<see cref="AlcanceDatosServiceExtensions.CentroParaGestionVisibleAsync"/>): el rol Cliente ve los Centros de su
/// Cliente empresarial y sus canales, pero recibe ambos campos a <c>null</c>, así que no se le ofrece «Abrir portal». Es el
/// mismo corte que la dirección del portal en <c>ObtenerAcreditacionesDelDocumentoQuery</c> y <c>ObtenerDocumentosQuery</c>
/// (decisión de Chris del 2026-11-12, opción B, para la dirección; las notas internas del canal siguen el mismo corte).
/// El rol Consulta (de gestión en solo lectura, no de portal, por cualquier vía: Tenant de origen, Tenant beneficiario delegado por
/// Asignación de Operación o delegación heredada) SÍ recibe ambos campos: es la regla operativa de la opción C (DECISION_LOG
/// 2026-11-14, «Tanda 1 de decisiones pendientes», punto 1), distinta de la de trazabilidad interna de
/// <c>SituacionDocumentosEnCentrosService.RolesQueLeenReclamaciones</c>. De esa lista Consulta queda fuera, pero esa regla se
/// aplica en puntos concretos (el registro de los cambios de estado anotados a mano, los rastros de reclamaciones y el último
/// motivo del historial de rechazos de las acreditaciones) y no corta los campos de este canal: no es un corte general de todo lo que un
/// Gestor CAE deja anotado (ver el comentario de esa lista).
/// Guardar el canal exige el mismo alcance de gestión (<c>EditarCanalGestionCommand</c>): si un formulario de edición se
/// precargara con estos campos a <c>null</c>, el servidor rechazaría el guardado, así que no se pierden datos.
///
/// <see cref="CanalGestionResumenDto.UrlAcceso"/> nunca lleva usuario ni contraseña: si la dirección guardada puede llevarlos
/// (<see cref="CredencialesEnUrl"/>), no sale nada de ella y <see cref="CanalGestionResumenDto.UrlAccesoOculta"/> dice que existe.
/// Quien edite el canal no puede reenviar lo que recibió como si fuera lo guardado: ver
/// <c>EditarCanalGestionCommand.CambiarUrlAcceso</c>.
///
/// <see cref="CanalGestionResumenDto.ProveedorPlataformaCaeNombre"/> es
/// <c>null</c> cuando <see cref="CanalGestionResumenDto.ProveedorPlataformaCaeId"/>
/// también lo es — canal migrado desde el antiguo texto libre sin match
/// automático (Lote 2-B), pendiente de resolver en la próxima edición.
/// </summary>
[AreaDelEncargo("Centros")]
public record ObtenerCanalesGestionDeCentroQuery(Guid CentroId) : IRequest<IReadOnlyList<CanalGestionResumenDto>>;

/// <param name="AcreditacionesQueVolverianAPendiente">
/// Cuántas acreditaciones de Documentos no sustituidos volverían a Pendiente de subir si el Centro cambiara de Plataforma
/// CAE en este acceso. Solo se cuenta para quien gestiona el Centro.
/// </param>
/// <param name="UrlAccesoOculta">
/// Hay una dirección guardada que no se devuelve porque puede llevar credenciales. Solo lo sabe quien gestiona el Centro; para el
/// resto es <c>false</c>, igual que si no hubiera dirección.
/// </param>
public record CanalGestionResumenDto(
    Guid Id,
    TipoCanalGestion Tipo,
    string EtiquetaProposito,
    bool EsPrincipal,
    Guid? ProveedorPlataformaCaeId,
    string? ProveedorPlataformaCaeNombre,
    string? UrlAcceso,
    string? EmailsDestinatarios,
    string? NombreContacto,
    string? Notas,
    bool TieneCredenciales,
    Guid Version,
    bool UrlAccesoOculta = false,
    int AcreditacionesQueVolverianAPendiente = 0);

public class ObtenerCanalesGestionDeCentroQueryHandler(
    ICentrosQueryContext dbContext, IProveedoresPlataformaCaeQueryContext proveedoresContext, IAlcanceDatosService alcanceDatos,
    IAcreditacionesDelCanal acreditaciones)
    : IRequestHandler<ObtenerCanalesGestionDeCentroQuery, IReadOnlyList<CanalGestionResumenDto>>
{
    public async Task<IReadOnlyList<CanalGestionResumenDto>> Handle(
        ObtenerCanalesGestionDeCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return [];

        // La dirección del portal y las notas, solo para quien gestiona el Centro: para el rol Cliente,
        // ObtenerCentroIdsParaGestionAsync da la lista vacía y ambos campos salen a null (fallo cerrado). Se corta aquí y no en la pantalla, porque el mismo DTO lo pintan Centro 360, el Context Workspace y la
        // vista rápida de la Gestión.
        var gestiona = await alcanceDatos.CentroParaGestionVisibleAsync(request.CentroId, cancellationToken);

        var canales = await dbContext.CanalesGestionDocumental
            .Where(c => c.CentroId == request.CentroId)
            .OrderByDescending(c => c.EsPrincipal)
            .ThenBy(c => c.EtiquetaProposito)
            .Select(c => new
            {
                c.Id,
                c.Tipo,
                c.EtiquetaProposito,
                c.EsPrincipal,
                c.ProveedorPlataformaCaeId,
                c.UrlAcceso,
                c.EmailsDestinatarios,
                c.NombreContacto,
                c.Notas,
                TieneCredenciales = c.Usuario != null,
                c.Version
            })
            .ToListAsync(cancellationToken);

        var proveedorIds = canales.Where(c => c.ProveedorPlataformaCaeId.HasValue)
            .Select(c => c.ProveedorPlataformaCaeId!.Value).ToHashSet();

        var nombresPorProveedor = await proveedoresContext.ProveedoresPlataformaCae
            .Where(p => proveedorIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Nombre })
            .ToDictionaryAsync(p => p.Id, p => p.Nombre, cancellationToken);

        var queVolverian = await acreditaciones.ContarQueVolverianAPendienteAsync(
            gestiona ? canales.Select(c => c.Id).ToList() : [], cancellationToken);

        return canales
            .Select(c => new CanalGestionResumenDto(
                c.Id, c.Tipo, c.EtiquetaProposito, c.EsPrincipal, c.ProveedorPlataformaCaeId,
                c.ProveedorPlataformaCaeId.HasValue ? nombresPorProveedor.GetValueOrDefault(c.ProveedorPlataformaCaeId.Value) : null,
                gestiona ? CredencialesEnUrl.Visible(c.UrlAcceso) : null, c.EmailsDestinatarios, c.NombreContacto, gestiona ? c.Notas : null,
                c.TieneCredenciales, c.Version, gestiona && CredencialesEnUrl.Contiene(c.UrlAcceso),
                queVolverian.GetValueOrDefault(c.Id)))
            .ToList();
    }
}
