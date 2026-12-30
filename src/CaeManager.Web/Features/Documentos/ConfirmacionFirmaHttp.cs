using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Documentos;

/// <summary>La aceptación solo sirve para el mismo actor, destino y copias. Cada petición vuelve a autorizar y armar.</summary>
internal static class ConfirmacionFirmaHttp
{
    // Una instancia por petición. Solo se consulta la referencia al servir el ZIP.
    // Un reintento tras rollback debe volver a registrar todas las confirmaciones.
    internal sealed class Descarga(HttpContext contexto, string via, Guid destino, CancellationToken ct,
        Guid? clienteEmpresarialId = null)
    {
        private string? _aceptada;
        public IResult? Aviso { get; private set; }

        public bool Aceptada(RevisionFirmas revision) => _aceptada == revision.Referencia;

        public async Task<bool> ConfirmarAsync(RevisionFirmas revision)
        {
            _aceptada = null;
            var referencia = revision.Referencia;
            Aviso = await RevisarAsync(contexto, revision, via, destino, ct, clienteEmpresarialId);
            if (Aviso is not null) return false;
            _aceptada = referencia;
            return true;
        }
    }

    internal static async Task<IResult?> RevisarAsync(HttpContext contexto, RevisionFirmas revision,
        string via, Guid destino, CancellationToken ct, Guid? clienteEmpresarialId = null)
    {
        CabecerasArchivoSensible.ProhibirCache(contexto);
        var servicios = contexto.RequestServices;
        var actor = await servicios.GetRequiredService<IActorAuditoria>().ObtenerAsync();
        if (Validar(contexto, revision, via, destino, clienteEmpresarialId, actor) is { } aviso)
            return aviso;

        await servicios.GetRequiredService<RegistroConfirmacionFirma>().RegistrarAsync(revision, via, destino, actor, ct);
        return null;
    }

    private static IResult? Validar(HttpContext contexto, RevisionFirmas revision, string via,
        Guid destino, Guid? clienteEmpresarialId, ActorAuditoria actor)
    {
        var servicios = contexto.RequestServices;
        if (actor.ActorRealUsuarioId is not { } real || real == Guid.Empty ||
            servicios.GetRequiredService<ITenantActual>().TenantId is not { } tenant)
            return Results.NotFound();

        var protector = servicios.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("TALVEG.ConfirmarFirma.v1", tenant.ToString(), real.ToString(),
                $"{actor.UsuarioSimuladoId}/{actor.Via}/{actor.ViaAccesoId}/{via}/{destino}/{clienteEmpresarialId}")
            .ToTimeLimitedDataProtector();
        var peticion = contexto.Request;
        var aceptacion = peticion.Headers["X-Confirmar-Firmas"].ToString();
        if (aceptacion.Length == 0)
            aceptacion = peticion.Query["confirmarFirmas"].ToString();

        if (Coincide(protector, aceptacion, revision.Referencia)) return null;

        var reto = protector.Protect(revision.Referencia, TimeSpan.FromMinutes(2));
        var textos = servicios.GetRequiredService<IStringLocalizer<Recursos.TextosDocumentos>>();
        var mensaje = textos["ConfirmarCopiasFirmadas", revision.Mensaje].Value;
        if (peticion.Headers["X-Descarga-Talveg"] == "1")
        {
            contexto.Response.Headers["X-Revision-Firmas"] = reto;
            return Results.Text(mensaje, "text/plain; charset=utf-8", statusCode: StatusCodes.Status409Conflict);
        }

        // También para el visor en iframe y los enlaces directos sin JavaScript. El formulario conserva el destino.
        var campo = clienteEmpresarialId is { } id ? $"<input type=hidden name=cliente value=\"{id:D}\">" : "";
        contexto.Response.Headers["Referrer-Policy"] = "no-referrer";
        var idioma = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ca" ? "ca" : "es";
        var titulo = WebUtility.HtmlEncode(textos["RevisarFirmas"].Value);
        var boton = WebUtility.HtmlEncode(textos["ConfirmarYContinuar"].Value);
        return Results.Content($"""
            <!doctype html><html lang="{idioma}"><meta charset="utf-8"><title>{titulo}</title>
            <main><h1>{titulo}</h1>
            <p>{WebUtility.HtmlEncode(mensaje).Replace("\n", "<br>")}</p>
            <form method="get">{campo}<button name="confirmarFirmas" value="{reto}">{boton}</button></form>
            </main></html>
            """, "text/html; charset=utf-8", statusCode: StatusCodes.Status409Conflict);
    }

    private static bool Coincide(ITimeLimitedDataProtector protector, string aceptacion, string referencia)
    {
        if (string.IsNullOrEmpty(aceptacion)) return false;
        try { return protector.Unprotect(aceptacion) == referencia; }
        catch (CryptographicException) { return false; }
    }
}
