using CaeManager.Domain.Common;

namespace CaeManager.Domain.Comunicaciones;

public enum ResultadoLecturaVegaAdjunto
{
    /// <summary>Vega leyó el adjunto y devolvió una lectura, con la confianza que sea.</summary>
    Leida = 0,

    /// <summary>La llamada a Vega falló. No se reintenta: el Gestor CAE sigue pudiendo pedir la lectura a demanda.</summary>
    Fallida = 1
}

/// <summary>
/// Lo que Vega leyó de un adjunto de entrada al ingerirlo (DN-K, D1 a D3, 2026-11-22). Solo guarda los datos con los que
/// se deriva el estado del reparto: si es CAE según Vega, el tipo, la confianza y el dueño cuando lo fija un único
/// DNI o CIF. Nunca guarda candidatos por nombre. El estado (CAE, no CAE, dudoso) no se guarda: se deriva al leerlo.
///
/// <para>
/// Vive en el Tenant propietario del adjunto. Sin navegación desde <see cref="AdjuntoMensaje"/>, como
/// <see cref="RespuestaSugerida"/>: la FK compuesta con el Tenant hacia el adjunto y la unicidad por adjunto las crea en
/// SQL la migración. La fila no cambia tras escribirse: el rol de la aplicación solo tiene SELECT e INSERT.
/// </para>
/// </summary>
public class LecturaVegaAdjunto : EntidadConTenant, CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria
{
    // DEC-38, como el resumen de ClasificacionRelevanciaCae o de SugerenciaGestionCorreo: el tipo detectado es texto
    // libre de la IA sacado del contenido de un tercero. cae_app_soporte no tiene concesión sobre esta tabla y sí sobre
    // RegistrosAuditoria: sin esta marca, Soporte TALVEG lo leería ahí. Lo demás de la fila (resultado, EsCae, confianza,
    // identificadores, modelo y código de fallo) no es contenido y queda en claro. La marca es del Núcleo; el
    // interceptor no nombra este tipo (ADR-013).
    IReadOnlyCollection<string> CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(TipoDetectado)];

    public const int LongitudMaximaTipoDetectado = 150;
    public const int LongitudMaximaModelo = 200;
    public const int LongitudMaximaMotivoFallo = 100;

    public Guid AdjuntoMensajeId { get; private set; }
    public ResultadoLecturaVegaAdjunto Resultado { get; private set; }

    /// <summary>Lo que Vega dijo: <c>null</c> si no se pronunció o si la lectura falló.</summary>
    public bool? EsCae { get; private set; }

    public string? TipoDetectado { get; private set; }

    /// <summary>El tipo de documento del Tenant cuando el detectado casa con uno solo.</summary>
    public Guid? TipoDocumentoPropuestoId { get; private set; }

    /// <summary>Confianza general de Vega, de 0 a 100. Cero en una lectura fallida.</summary>
    public int Confianza { get; private set; }

    /// <summary>El dueño, solo si un único Trabajador casa por DNI o una única Empresa por CIF. Nunca los dos.</summary>
    public Guid? DuenoTrabajadorId { get; private set; }
    public Guid? DuenoEmpresaId { get; private set; }

    /// <summary>Versión concreta del modelo que atendió la llamada, si el proveedor la devuelve.</summary>
    public string? Modelo { get; private set; }

    /// <summary>Código del error de una lectura fallida; nunca el mensaje ni datos del adjunto.</summary>
    public string? MotivoFallo { get; private set; }

    public DateTime LeidaEnUtc { get; private set; }

    public bool TieneDuenoUnico => DuenoTrabajadorId is not null || DuenoEmpresaId is not null;

    private LecturaVegaAdjunto()
    {
    }

    private LecturaVegaAdjunto(Guid adjuntoMensajeId, ResultadoLecturaVegaAdjunto resultado, DateTime leidaEnUtc)
    {
        if (adjuntoMensajeId == Guid.Empty)
            throw new ArgumentException("La lectura debe pertenecer a un adjunto.", nameof(adjuntoMensajeId));

        AdjuntoMensajeId = adjuntoMensajeId;
        Resultado = resultado;
        LeidaEnUtc = leidaEnUtc;
    }

    public static LecturaVegaAdjunto Leida(
        Guid adjuntoMensajeId, bool? esCae, string? tipoDetectado, Guid? tipoDocumentoPropuestoId, int confianza,
        Guid? duenoTrabajadorId, Guid? duenoEmpresaId, string? modelo, DateTime leidaEnUtc)
    {
        if (confianza is < 0 or > 100)
            throw new ArgumentException("La confianza debe estar entre 0 y 100.", nameof(confianza));
        if (duenoTrabajadorId is not null && duenoEmpresaId is not null)
            throw new InvalidOperationException("El dueño es un Trabajador o una Empresa, no los dos.");

        return new LecturaVegaAdjunto(adjuntoMensajeId, ResultadoLecturaVegaAdjunto.Leida, leidaEnUtc)
        {
            EsCae = esCae,
            TipoDetectado = Recortar(tipoDetectado, LongitudMaximaTipoDetectado),
            TipoDocumentoPropuestoId = tipoDocumentoPropuestoId,
            Confianza = confianza,
            DuenoTrabajadorId = duenoTrabajadorId,
            DuenoEmpresaId = duenoEmpresaId,
            Modelo = Recortar(modelo, LongitudMaximaModelo),
        };
    }

    public static LecturaVegaAdjunto Fallida(Guid adjuntoMensajeId, string motivoFallo, DateTime leidaEnUtc)
    {
        if (string.IsNullOrWhiteSpace(motivoFallo))
            throw new ArgumentException("Una lectura fallida lleva el código del error.", nameof(motivoFallo));

        return new LecturaVegaAdjunto(adjuntoMensajeId, ResultadoLecturaVegaAdjunto.Fallida, leidaEnUtc)
        {
            MotivoFallo = Recortar(motivoFallo, LongitudMaximaMotivoFallo),
        };
    }

    private static string? Recortar(string? valor, int maximo) =>
        valor is { Length: > 0 } texto && texto.Length > maximo ? texto[..maximo] : valor;
}
