using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Puestos.Queries;

/// <summary>
/// Puestos de un Cliente empresarial: los propios y los del catálogo común, con lo habilitado para él. También los Clientes
/// empresariales que ve quien pregunta, para elegir otro. Sin <paramref name="ClienteEmpresarialId"/>, el primero por nombre.
/// </summary>
[AreaDelEncargo("TiposDocumento")]
public record ObtenerPuestosQuery(Guid? ClienteEmpresarialId = null) : IRequest<PuestosDto>;

/// <param name="ClienteEmpresarialId">El que se enseña; nulo si no hay ninguno o si el pedido no está a su alcance.</param>
/// <param name="TiposParaPedir">Los tipos de documento de Trabajador que se pueden añadir a un puesto; vacío si no puede gestionar.</param>
public sealed record PuestosDto(
    IReadOnlyList<ClienteDePuestosDto> Clientes, Guid? ClienteEmpresarialId, IReadOnlyList<PuestoDto> Puestos, bool PuedeGestionar,
    IReadOnlyList<DocumentoDePuestoDto> TiposParaPedir)
{
    public static readonly PuestosDto Vacio = new([], null, [], false, []);
}

public sealed record ClienteDePuestosDto(Guid Id, string Nombre);

/// <param name="EsPropio">Falso si es del catálogo común, que no se edita.</param>
/// <param name="Documentos">Los que se piden. En un puesto del catálogo común va vacío: sus documentos no se deciden aquí.</param>
/// <param name="Version">Del puesto propio; nula en el catálogo común.</param>
/// <param name="VersionHabilitacion">Nula si nadie lo ha habilitado ni deshabilitado todavía.</param>
public sealed record PuestoDto(
    Guid Id, string Nombre, string? CodigoCno, bool EsPropio, IReadOnlyList<DocumentoDePuestoDto> Documentos,
    bool Habilitado, Guid? Version, Guid? VersionHabilitacion);

public sealed record DocumentoDePuestoDto(Guid TipoDocumentoId, string Nombre);

public class ObtenerPuestosQueryHandler(
    IPuestosClienteEmpresarialQueryContext contexto, ICatalogoBaseQueryContext catalogo, IEmpresasQueryContext empresas,
    ITiposDocumentoQueryContext tipos, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerPuestosQuery, PuestosDto>
{
    public async Task<PuestosDto> Handle(ObtenerPuestosQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return PuestosDto.Vacio;
        if (await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, cancellationToken) is not { } filtro)
            return PuestosDto.Vacio;

        var visibles = empresas.ClientesEmpresarialesParaPlantillas();
        if (filtro.ClienteEmpresarialIds is { } ids)
            visibles = visibles.Where(e => ids.Contains(e.Id));
        var clientes = await visibles.OrderBy(e => e.RazonSocial).ThenBy(e => e.Id)
            .Select(e => new ClienteDePuestosDto(e.Id, e.RazonSocial)).ToListAsync(cancellationToken);

        // El filtro de lectura ya exige el lado de gestión y limita los Clientes empresariales a la cartera: solo falta la capacidad.
        var puedeGestionar = await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken);

        var elegido = request.ClienteEmpresarialId is { } pedido
            ? clientes.FirstOrDefault(c => c.Id == pedido)
            : clientes.FirstOrDefault();
        if (elegido is null)
            return new PuestosDto(clientes, null, [], puedeGestionar, []);
        var clienteEmpresarialId = elegido.Id;

        var habilitaciones = await contexto.HabilitacionesPuestoClienteEmpresarial
            .Where(h => h.ClienteEmpresarialId == clienteEmpresarialId)
            .Select(h => new { PuestoId = (h.PuestoPropioId ?? h.PuestoCatalogoId)!.Value, h.Habilitado, h.Version })
            .ToDictionaryAsync(h => h.PuestoId, cancellationToken);
        var propios = await contexto.PuestosClienteEmpresarial
            .Where(p => p.ClienteEmpresarialId == clienteEmpresarialId)
            .Select(p => new
            {
                p.Id, p.Nombre, p.CodigoCno, p.Version,
                Documentos = p.Documentos.Where(d => d.Activo).Select(d => d.TipoDocumentoId).ToList(),
            })
            .ToListAsync(cancellationToken);
        var comunes = await catalogo.CatalogoPuestos.Where(p => p.Activo)
            .Select(p => new { p.Id, p.Nombre }).ToListAsync(cancellationToken);

        var tipoIds = propios.SelectMany(p => p.Documentos).Distinct().ToList();
        var nombres = await tipos.TiposDocumento.Where(t => tipoIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Nombre }).ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var puestos = propios
            .Select(p => Crear(p.Id, p.Nombre, p.CodigoCno, true, p.Version,
                p.Documentos.Where(nombres.ContainsKey).Select(id => new DocumentoDePuestoDto(id, nombres[id]))
                    .OrderBy(d => d.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList()))
            .Concat(comunes.Select(p => Crear(p.Id, p.Nombre, null, false, null, [])))
            .OrderBy(p => p.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id)
            .ToList();
        // Mismo criterio que ObtenerTiposDocumentoQuery con ParaAltaNueva: un tipo archivado no se ofrece, solo se conserva.
        List<DocumentoDePuestoDto> paraPedir = puedeGestionar
            ? await tipos.TiposDocumento.Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador && !t.Archivado)
                .OrderBy(t => t.Nombre).Select(t => new DocumentoDePuestoDto(t.Id, t.Nombre)).ToListAsync(cancellationToken)
            : [];
        return new PuestosDto(clientes, clienteEmpresarialId, puestos, puedeGestionar, paraPedir);

        PuestoDto Crear(Guid id, string nombre, string? cno, bool propio, Guid? version, IReadOnlyList<DocumentoDePuestoDto> documentos)
        {
            var habilitacion = habilitaciones.GetValueOrDefault(id);
            return new PuestoDto(id, nombre, cno, propio, documentos, habilitacion?.Habilitado ?? false, version, habilitacion?.Version);
        }
    }
}
