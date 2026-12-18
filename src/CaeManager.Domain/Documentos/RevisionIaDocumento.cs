using CaeManager.Domain.Common;

namespace CaeManager.Domain.Documentos;

/// <summary>
/// Aviso pendiente generado por la verificación IA de un Documento (ver
/// VerificacionIaDocumentoService, TipoDocumento.VerificacionIaActiva): la
/// IA leyó el archivo real y dejó una propuesta para confirmación humana,
/// con los motivos de revisión detectados. Nunca corrige nada
/// por sí sola — solo deja constancia de qué revisar; un Gestor CAE decide
/// si hace falta actuar y marca la revisión como hecha.
/// </summary>
public class RevisionIaDocumento : EntidadConTenant
{
    public const int LongitudMaximaTipoDetectado = 150;
    public const int LongitudMaximaMotivo = 500;

    public Guid DocumentoId { get; private set; }
    /// <summary>Auditoría de la extracción que generó esta revisión. Null únicamente en revisiones históricas que no se pueden asociar sin adivinar.</summary>
    public Guid? AuditoriaExtraccionIaId { get; private set; }
    public int ConfianzaGeneral { get; private set; }
    public string? TipoDetectado { get; private set; }
    public DateOnly? FechaEmisionDetectada { get; private set; }
    public DateOnly? FechaVencimientoDetectada { get; private set; }
    public bool? TieneFirmaDetectada { get; private set; }

    /// <summary>Explicación legible de por qué se generó esta revisión (p. ej. "Confianza baja (62%); la fecha de emisión introducida no coincide con la detectada"). Construida por VerificacionIaDocumentoService, no por la IA directamente.</summary>
    public string Motivo { get; private set; } = string.Empty;

    /// <summary>El motivo incluye una alerta determinista (ver <see cref="MotivosRevisionIa"/>): no se acepta en bloque.</summary>
    public bool TieneAlertaDeterminista => MotivosRevisionIa.ContieneAlerta(Motivo);

    /// <summary>La verificación cotejó el nombre leído con el Trabajador y era el suyo (ver <see cref="MotivosRevisionIa.TitularCotejado"/>).</summary>
    public bool TieneTitularCotejado => MotivosRevisionIa.ContieneTitularCotejado(Motivo);

    public bool Resuelta { get; private set; }
    // Durante el relevo solo el modelo con los tokens de concurrencia escribe esta marca.
    public bool ResolucionConControl { get; private set; }
    public DateTime CreadaEnUtc { get; private set; } = DateTime.UtcNow;

    private RevisionIaDocumento()
    {
    }

    private RevisionIaDocumento(
        Guid documentoId, int confianzaGeneral, string? tipoDetectado, DateOnly? fechaEmisionDetectada,
        DateOnly? fechaVencimientoDetectada, bool? tieneFirmaDetectada, string motivo)
    {
        if (documentoId == Guid.Empty)
            throw new ArgumentException("La revisión debe estar ligada a un documento.", nameof(documentoId));
        if (confianzaGeneral is < 0 or > 100)
            throw new ArgumentException("La confianza general debe estar entre 0 y 100.", nameof(confianzaGeneral));
        if (string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("Debe indicarse el motivo de la revisión.", nameof(motivo));

        DocumentoId = documentoId;
        ConfianzaGeneral = confianzaGeneral;
        TipoDetectado = tipoDetectado?.Length > LongitudMaximaTipoDetectado ? tipoDetectado[..LongitudMaximaTipoDetectado] : tipoDetectado;
        FechaEmisionDetectada = fechaEmisionDetectada;
        FechaVencimientoDetectada = fechaVencimientoDetectada;
        TieneFirmaDetectada = tieneFirmaDetectada;
        Motivo = MotivosRevisionIa.Acotar(motivo);
    }

    public static RevisionIaDocumento Crear(
        Guid documentoId, int confianzaGeneral, string? tipoDetectado, DateOnly? fechaEmisionDetectada,
        DateOnly? fechaVencimientoDetectada, bool? tieneFirmaDetectada, string motivo) =>
        new(documentoId, confianzaGeneral, tipoDetectado, fechaEmisionDetectada, fechaVencimientoDetectada, tieneFirmaDetectada, motivo);

    public void ActualizarLecturaOficial(string motivo, DateOnly? fechaEmision)
    {
        if (Resuelta) return;
        // Si el nuevo archivo no aporta fecha, tampoco se puede aceptar la del anterior.
        FechaEmisionDetectada = fechaEmision;
        IncorporarAlertaOficial(motivo);
    }

    public void IncorporarAlertaOficial(string motivo)
    {
        if (Resuelta || !MotivosRevisionIa.ContieneAlerta(motivo) || Motivo.StartsWith(motivo, StringComparison.Ordinal))
            return;
        var actualizado = $"{motivo} {Motivo}";
        if (actualizado.Length > LongitudMaximaMotivo && TieneAlertaDeterminista)
        {
            var anteriores = MotivosRevisionIa.ExtraerAlertas(Motivo).Distinct(StringComparer.Ordinal)
                .Where(a => !motivo.Contains(a, StringComparison.Ordinal));
            actualizado = string.Join(" ", anteriores.Prepend(motivo));
        }
        Motivo = MotivosRevisionIa.Acotar(actualizado);
    }

    public void Resolver()
    {
        ResolucionConControl = true;
        Resuelta = true;
    }

    public void ReabrirSiDifiereDeLaVerificacion(string motivos, DateOnly? fechaEmision)
    {
        if (!Resuelta || ResolucionConControl || Motivo == motivos) return;

        Resuelta = false;
        FechaEmisionDetectada = fechaEmision;
        var anteriores = MotivosRevisionIa.ExtraerAlertas(Motivo)
            .Where(a => !motivos.Contains(a, StringComparison.Ordinal));
        Motivo = MotivosRevisionIa.Acotar(string.Join(" ", anteriores.Prepend(motivos)));
    }

    public void VincularAuditoriaExtraccionIa(Guid auditoriaId)
    {
        if (auditoriaId == Guid.Empty)
            throw new ArgumentException("Debe indicarse la auditoría de extracción.", nameof(auditoriaId));
        if (AuditoriaExtraccionIaId is not null)
            throw new InvalidOperationException("La revisión ya está ligada a una auditoría de extracción.");

        AuditoriaExtraccionIaId = auditoriaId;
    }
}
