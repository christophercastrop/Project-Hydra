using System.Globalization;
using System.Net;
using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Email;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Inbound.Caducidades;

internal sealed class CorreoAvisosInternosInbound(
    IServiceScopeFactory ambitos, IOptions<SmtpEmailOptions> smtp, IHostEnvironment entorno,
    ILogger<CorreoAvisosInternosInbound> logger) : ICanalAvisosInternosInbound
{
    private static readonly ResourceManager Textos = new(typeof(CorreoAvisosInternosInbound));

    public async Task<bool> EntregarAsync(Guid entregaId, Guid usuarioId, CanalAvisoInbound canal, string? correo,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // La confirmación del ejecutor deja la entrega disponible para la consulta del Inicio.
        if (canal == CanalAvisoInbound.InicioSesion)
            return true;
        if (canal != CanalAvisoInbound.Correo || string.IsNullOrWhiteSpace(correo)
            || AmbitoTenantExplicito.TenantIdActual is not { } tenantId)
            return false;

        var basePublica = UrlBasePublica.Normalizar(smtp.Value.UrlBasePublica, exigirHttps: !entorno.IsDevelopment());
        if (basePublica is null)
        {
            logger.LogWarning("No se pudo enviar el aviso interno de Inbound. Falta una URL pública válida.");
            return false;
        }

        // El proceso de fondo no tiene la cultura de la cuenta. La dirección sigue siendo la revalidada por el ejecutor.
        await using var ambito = ambitos.CreateAsyncScope();
        var servicios = ambito.ServiceProvider;
        var idioma = await servicios.GetRequiredService<CaeManagerDbContext>().Users.AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.Id == usuarioId && u.EmailConfirmed && u.Email == correo)
            .Select(u => (IdiomaPreferido?)u.Idioma)
            .SingleOrDefaultAsync(cancellationToken);
        if (idioma is null)
            return false;

        var cultura = CultureInfo.GetCultureInfo(idioma == IdiomaPreferido.Catalan ? "ca-ES" : "es-ES");
        var enlace = WebUtility.HtmlEncode(basePublica.AbsoluteUri);
        var cuerpo = $"""
            <p>{WebUtility.HtmlEncode(Textos.GetString("Mensaje", cultura))}</p>
            <p><a href="{enlace}">{WebUtility.HtmlEncode(Textos.GetString("Accion", cultura))}</a></p>
            """;

        cancellationToken.ThrowIfCancellationRequested();
        var resultado = await servicios.GetRequiredService<IEmailService>().EnviarAsync(
            correo, Textos.GetString("Asunto", cultura)!, cuerpo, TipoAvisoCorreo.Informativo,
            cancellationToken: cancellationToken);
        if (resultado.EsFallido)
        {
            // Solo se registran categorías conocidas. La respuesta del transporte puede contener la dirección.
            var tipo = resultado.Error.Codigo switch
            {
                EnvioCorreoOptions.CodigoErrorEnvioCerrado => "GuardaCerrada",
                SmtpEmailService.CodigoNoConfigurado => "NoConfigurado",
                _ => "Transporte"
            };
            logger.LogWarning("Falló el correo del aviso interno de Inbound. Tipo {Tipo}.", tipo);
        }
        return resultado.EsExitoso;
    }
}
