using System.Globalization;
using System.Resources;
using System.Text.Json;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Domain.Notificaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.BandejaSalida;

public sealed class SuscriptorAvisoCredencialRevocada(CaeManagerDbContext db, DirectorioUsuariosTenant directorio)
    : ISuscriptorEventoBandejaSalida
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Infrastructure.BandejaSalida.Recursos.AvisoCredencialRevocada", typeof(SuscriptorAvisoCredencialRevocada).Assembly);

    public string Nombre => "Inbound.AvisoCredencialRevocada";

    public bool Atiende(string tipo) => tipo == CredencialRevocadaEnOtroAmbito.TipoEstable;

    public async Task ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
    {
        if (evento.VersionEsquema != 1)
            throw new InvalidOperationException("Versión desconocida del aviso de revocación.");
        var hecho = JsonSerializer.Deserialize<CredencialRevocadaEnOtroAmbito>(evento.Payload)
            ?? throw new InvalidOperationException("Faltan los datos de la revocación.");

        // El despachador fija el Tenant propietario. Se releen el contrato y las carteras en cada intento.
        var contrato = await db.ContratosAcceso.Where(c => c.Id == hecho.ContratoAccesoId)
            .Select(c => new { c.Id, c.ClienteEmpresarialId })
            .SingleOrDefaultAsync(cancellationToken);
        if (contrato is null) return;

        var destinatarios = await directorio.DestinatariosDeRevocacionAsync(
            contrato.ClienteEmpresarialId, hecho.RevocadaPorUsuarioId, cancellationToken);
        if (destinatarios.Count == 0) return;

        // La credencial se revoca una sola vez. Todos sus contratos comparten el origen del aviso y el índice
        // único por Tenant y destinatario. El despachador confirma los avisos y la marca en la misma transacción.
        var avisados = await db.NotificacionesUsuario.Where(n => n.EventoOrigenId == hecho.CredencialId)
            .Select(n => n.UsuarioDestinatarioId).ToHashSetAsync(cancellationToken);
        foreach (var (usuarioId, idioma) in destinatarios)
        {
            if (avisados.Contains(usuarioId)) continue;
            var cultura = CultureInfo.GetCultureInfo(idioma == IdiomaPreferido.Catalan ? "ca-ES" : "es-ES");
            db.NotificacionesUsuario.Add(new NotificacionUsuario(
                usuarioId, Textos.GetString("Titulo", cultura)!, Textos.GetString("Mensaje", cultura)!,
                $"/inbound/contratos/{contrato.Id:D}", Textos.GetString("Accion", cultura), hecho.CredencialId));
        }
    }
}
