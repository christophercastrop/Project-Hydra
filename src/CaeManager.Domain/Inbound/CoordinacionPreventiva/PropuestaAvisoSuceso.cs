using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CoordinacionPreventiva;

public enum MotivoAvisoSuceso
{
    Accidente = 1,
    Paralizacion = 2,
}

/// <summary>Propuesta interna. Los destinatarios se consultan en el suceso, sin copiar datos de personas ni enviar mensajes.</summary>
public sealed class PropuestaAvisoSuceso : EntidadConTenant
{
    public Guid SucesoId { get; private set; }
    public Guid EventoId { get; private set; }
    public Guid CambioConfiguracionId { get; private set; }
    public MotivoAvisoSuceso Motivo { get; private set; }
    public DateTime PreparadaEnUtc { get; private set; }

    private PropuestaAvisoSuceso() { }

    public static bool Corresponde(SucesoPreventivoCentro suceso, MotivoAvisoSuceso motivo) =>
        !suceso.CerradoEnUtc.HasValue && motivo switch
        {
            MotivoAvisoSuceso.Accidente => suceso.Tipo == TipoSucesoPreventivo.Accidente && suceso.EmpresasPresentesCentro.Length > 0,
            MotivoAvisoSuceso.Paralizacion => suceso.ParalizadaEnUtc.HasValue && suceso.EmpresasAlParalizar is { Length: > 0 },
            _ => false,
        };

    public static PropuestaAvisoSuceso Preparar(SucesoPreventivoCentro suceso, MotivoAvisoSuceso motivo,
        Guid eventoId, Guid cambioConfiguracionId, DateTime ahoraUtc)
    {
        if (eventoId == Guid.Empty || cambioConfiguracionId == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc
            || ahoraUtc < suceso.RegistradoEnUtc || motivo == MotivoAvisoSuceso.Paralizacion && ahoraUtc < suceso.ParalizadaEnUtc)
            throw new ArgumentException("Revisa el origen y la fecha de la propuesta.");
        if (!Corresponde(suceso, motivo))
            throw new InvalidOperationException("El suceso no requiere esta propuesta de aviso.");
        return new()
        {
            SucesoId = suceso.Id,
            Motivo = motivo,
            EventoId = eventoId,
            CambioConfiguracionId = cambioConfiguracionId,
            PreparadaEnUtc = ahoraUtc,
        };
    }
}
