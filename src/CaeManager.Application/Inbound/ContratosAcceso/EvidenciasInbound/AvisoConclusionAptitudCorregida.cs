using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Notificaciones;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>Alguien retiró o corrigió la conclusión de un certificado de aptitud ya registrado. Solo identificadores.</summary>
/// <param name="CorregidaPorEvidenciaId">La evidencia que la corrige; nula al retirarla sin poner otra.</param>
public sealed record ConclusionAptitudCorregida(
    Guid EvidenciaId, Guid ContratoAccesoId, Guid UsuarioId, Guid? CorregidaPorEvidenciaId = null) : IAvisoInbound
{
    public const string TipoEstable = "Inbound.ConclusionAptitudCorregida";

    [JsonIgnore]
    public string Tipo => TipoEstable;
    [JsonIgnore]
    public short VersionEsquema => 1;
    [JsonIgnore]
    public Guid AgregadoId => EvidenciaId;
    // Retirar una conclusión y enlazarle después otra son dos hechos de la misma evidencia: cada uno lleva su clave.
    [JsonIgnore]
    public string ClaveIdempotencia => CorregidaPorEvidenciaId is { } nueva ? $"{EvidenciaId:N}:{nueva:N}" : EvidenciaId.ToString("N");

    bool IAvisoInbound.DatosValidos() =>
        UsuarioId != Guid.Empty && ContratoAccesoId != Guid.Empty && CorregidaPorEvidenciaId != Guid.Empty;
}

/// <summary>
/// Avisa a los Administradores activos del Tenant del Cliente empresarial, menos a quien lo hizo. El aviso no dice de quién es el
/// certificado ni qué concluía. Si no hay otro Administrador no avisa a nadie: el cambio queda en la Auditoría.
/// </summary>
public sealed class SuscriptorConclusionAptitudCorregida(
    ITenantActual tenantActual, IDirectorioUsuariosService directorio, INotificacionUsuarioRepository notificaciones, TimeProvider reloj)
    : SuscriptorAvisoInbound<ConclusionAptitudCorregida>
{
    public const string Titulo = "Certificado de aptitud corregido";
    public const string Mensaje =
        "Se ha retirado o corregido la conclusión de un certificado de aptitud ya validado. Comprueba en los certificados de aptitud del contrato si queda alguno por corregir.";

    public override string Nombre => "Inbound.AvisoConclusionAptitudCorregida";

    public override bool Atiende(string tipo) => tipo == ConclusionAptitudCorregida.TipoEstable;
    protected override string ErrorDeEvento => "El evento de conclusión corregida no es válido.";

    protected override async Task<DateTime> PrepararAsync(Guid eventoId, ConclusionAptitudCorregida hecho, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } tenantId)
            throw new InvalidOperationException("El evento de conclusión corregida se procesa en su Tenant.");

        var administradores = await directorio.ObtenerCuentasActivasConRolAsync(tenantId, "Administrador", cancellationToken);
        foreach (var administrador in administradores.Where(a => a != hecho.UsuarioId))
            notificaciones.Agregar(new NotificacionUsuario(
                administrador, Titulo, Mensaje, $"/inbound/contratos/{hecho.ContratoAccesoId}", "Abrir el contrato", eventoId));
        return reloj.GetUtcNow().UtcDateTime;
    }
}
