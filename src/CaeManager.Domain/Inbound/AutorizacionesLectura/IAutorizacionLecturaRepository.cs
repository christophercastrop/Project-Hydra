namespace CaeManager.Domain.Inbound.AutorizacionesLectura;

/// <summary>Autorizaciones de lectura del modelo anterior por contrato de acceso.</summary>
public interface IAutorizacionLecturaRepository
{
    Task<IReadOnlyList<AutorizacionLecturaTrabajador>> ObtenerTrabajadoresAsync(
        Guid autorizacionId, CancellationToken cancellationToken = default);

    /// <summary>¿Hay ya una autorización sin revocar para ese Tenant destinatario y ese contrato?</summary>
    Task<bool> ExisteNoRevocadaAsync(Guid tenantDestinatarioId, Guid contratoAccesoId, CancellationToken cancellationToken = default);

    void Agregar(AutorizacionLecturaDocumental autorizacion);

    void AgregarTrabajador(AutorizacionLecturaTrabajador trabajador);
}
