using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Clientes.Queries.ObtenerClientePorId;

[AreaDelEncargo("Clientes")]
public record ObtenerClientePorIdQuery(Guid Id) : IRequest<ClienteDetalleDto?>;

/// <summary>
/// <paramref name="Version"/> viaja al formulario para volver en el Command
/// de edición: es lo que permite detectar que otra persona guardó mientras
/// tanto. Sin ella, el handler recarga la fila justo antes de escribir y el
/// token de concurrencia compara el valor consigo mismo — la columna existe,
/// pero nunca choca (ver EditarClienteCommandHandler).
///
/// <paramref name="Notas"/> es la «Nota interna» del equipo de gestión sobre el
/// Cliente empresarial: solo viaja a quien la lee según <see cref="IPoliticaNotaInterna"/>
/// (equipo del Tenant, o Sesión Privilegiada con acceso total). Al
/// Usuario de Cliente, que abre su propia ficha por alcance de lectura, le
/// llega <c>null</c>. Quien reenvía este campo a <c>EditarClienteCommand</c>
/// necesita un rol con escritura, y todos ellos son de gestión: ningún
/// llamador que pueda guardar recibe la nota vaciada.
///
/// <paramref name="NotaInternaVisible"/> dice a la página si pinta la tarjeta de la nota: la decide el
/// servidor con la misma política, así que la Sesión Privilegiada de acceso total la ve aunque sus claims
/// de rol hayan sido retirados (un <c>AuthorizeView</c> por rol no la vería).
/// </summary>
public record ClienteDetalleDto(
    Guid Id, string RazonSocial, string Cif, bool EsCritico, string? Notas, DateTime CreadoEnUtc,
    Guid? EjecutivoUsuarioId, Guid Version, bool NotaInternaVisible = false);

/// <summary>
/// F3b — reemplaza <c>IClientesQueryContext</c> por <c>IEmpresasQueryContext</c>:
/// lee por Id ya conocido, sin necesitar saber si la fila "es" Cliente
/// (lector de categoría B, ver f3b-clasificacion-lectores).
/// </summary>
public class ObtenerClientePorIdQueryHandler(
    IEmpresasQueryContext dbContext, IAlcanceDatosService alcanceDatos, IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerClientePorIdQuery, ClienteDetalleDto?>, IVisibilidadFichaDeAuditoria
{
    string IVisibilidadFichaDeAuditoria.EntidadTipo => "Cliente";

    async Task<bool> IVisibilidadFichaDeAuditoria.EsVisibleAsync(Guid entidadId, CancellationToken cancellationToken) =>
        await alcanceDatos.ClienteVisibleAsync(entidadId, cancellationToken)
        && await dbContext.Empresas.AnyAsync(e => e.Id == entidadId, cancellationToken);

    public async Task<ClienteDetalleDto?> Handle(ObtenerClientePorIdQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.ClienteVisibleAsync(request.Id, cancellationToken)) return null;

        // La ficha le llega al usuario de portal porque es la de su Cliente
        // empresarial (alcance de lectura, arriba); la nota interna, no: la
        // decide la misma política que el resto de fichas 360.
        var conNotaInterna = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);

        return await dbContext.Empresas
            .Where(c => c.Id == request.Id)
            .Select(c => new ClienteDetalleDto(
                c.Id, c.RazonSocial, c.Cif!, c.EsCritico ?? false, conNotaInterna ? c.Notas : null, c.CreadoEnUtc,
                c.EjecutivoUsuarioId, c.Version, conNotaInterna))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
