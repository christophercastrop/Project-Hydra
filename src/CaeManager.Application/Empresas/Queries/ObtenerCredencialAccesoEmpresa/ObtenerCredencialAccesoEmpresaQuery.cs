using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Empresas.Queries.ObtenerCredencialAccesoEmpresa;

[AreaDelEncargo("Empresas")]
public record ObtenerCredencialAccesoEmpresaQuery(Guid EmpresaId)
    : IRequest<CredencialAccesoEmpresaDto?>, IConsultaDeSecretosDeTenant;

/// <param name="UrlAcceso"><c>null</c> si la guardada puede llevar credenciales (<c>CredencialesEnUrl</c>).</param>
public record CredencialAccesoEmpresaDto(string? UrlAcceso, string? CampoEmpresa, string? Usuario, string? Contrasena, string? Notas)
{
    /// <summary>Hay una dirección guardada que no se devuelve porque puede llevar credenciales.</summary>
    public bool UrlAccesoOculta { get; init; }
}

public class ObtenerCredencialAccesoEmpresaQueryHandler(
    IEmpresasQueryContext dbContext, IAlcanceDatosService alcanceDatos, IRegistroAccesoDatoSensibleService registroAcceso)
    : IRequestHandler<ObtenerCredencialAccesoEmpresaQuery, CredencialAccesoEmpresaDto?>
{
    public async Task<CredencialAccesoEmpresaDto?> Handle(
        ObtenerCredencialAccesoEmpresaQuery request, CancellationToken cancellationToken)
    {
        // Alcance de GESTIÓN, no de lectura (REC-153): la cartera de lectura de
        // un usuario de portal (rol Cliente) incluye las contratistas de su
        // propio Cliente —es lo que ese portal existe para enseñar—, pero la
        // credencial de acceso a la plataforma externa de esa contratista es un
        // artefacto interno, no documentación. Con el alcance de lectura
        // (ObtenerEmpresaIdsVisiblesAsync) como puerta, ese usuario recibía la
        // contraseña en claro de una Empresa que solo debía poder consultar
        // como cliente, nunca administrar.
        //
        // Fuera de la cartera se responde como si no existiera: confirmar que la
        // fila existe ya seria decir algo sobre datos que no corresponden.
        if (!await alcanceDatos.EmpresaParaGestionVisibleAsync(request.EmpresaId, cancellationToken))
            return null;

        var fila = await dbContext.CredencialesAccesoEmpresa
            .Where(c => c.EmpresaId == request.EmpresaId)
            .Select(c => new { c.Id, Dto = new CredencialAccesoEmpresaDto(c.UrlAcceso, c.CampoEmpresa, c.Usuario, c.Contrasena, c.Notas) })
            .FirstOrDefaultAsync(cancellationToken);

        if (fila is null)
            return null;

        // Lectura efectiva: queda en la auditoría ANTES de entregar el dato, y si
        // no se puede registrar no se entrega (IRegistroAccesoDatoSensibleService).
        await registroAcceso.RegistrarAsync("CredencialAccesoEmpresa", fila.Id, cancellationToken);
        return fila.Dto with
        {
            UrlAcceso = CredencialesEnUrl.Visible(fila.Dto.UrlAcceso),
            UrlAccesoOculta = CredencialesEnUrl.Contiene(fila.Dto.UrlAcceso)
        };
    }
}
