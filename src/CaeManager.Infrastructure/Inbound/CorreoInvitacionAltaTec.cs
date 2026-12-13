using System.Net;
using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Email;

namespace CaeManager.Infrastructure.Inbound;

internal sealed class CorreoInvitacionAltaTec(IEmailService correo, bool habilitado, Uri? basePublica) : ICorreoInvitacionAltaTec
{
    private static readonly ResourceManager Textos = new(typeof(CorreoInvitacionAltaTec));

    public bool Habilitado => habilitado && basePublica is not null;

    public Task<Result> EnviarAsync(string destinatario, CancellationToken cancellationToken)
    {
        if (!habilitado || basePublica is null)
            return Task.FromResult(Result.Fallo(Error.Crear(SmtpEmailService.CodigoNoConfigurado, "El envío de invitaciones al alta no está habilitado.")));

        var enlace = WebUtility.HtmlEncode(new Uri(basePublica, "alta").AbsoluteUri);
        var cuerpo = $"""
            <p>{WebUtility.HtmlEncode(Textos.GetString("Invitacion"))}</p>
            <p><a href="{enlace}">{WebUtility.HtmlEncode(Textos.GetString("Accion"))}</a><br>{enlace}</p>
            <p>{WebUtility.HtmlEncode(Textos.GetString("Motivo"))}</p>
            """;
        return correo.EnviarAsync(
            destinatario,
            Textos.GetString("Asunto")!,
            cuerpo,
            TipoAvisoCorreo.InvitacionAltaTec,
            cancellationToken: cancellationToken);
    }
}

internal sealed class OpcionesInvitacionAltaTec
{
    public const string Seccion = "Inbound:InvitacionAltaTec";
    public bool Habilitada { get; set; }
}
