using CaeManager.Application.Common;
using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.DocumentosIa;

/// <summary>
/// Política de reintentos + reporte a Sentry para un <see cref="TrabajoAnalisisDocumento"/>
/// (D3, decisión del propietario del producto sobre el ruido en Sentry):
/// cada intento fallido deja una miga de pan con el tipo de excepción y el identificador del trabajo.
/// Se emite una sola alerta con ese historial al agotar <see cref="TrabajoAnalisisDocumento.MaximoIntentos"/>
/// o ante un fallo definitivo. El estado guarda el tipo de excepción y la alerta conserva el diagnóstico sin el mensaje.
///
/// El aislamiento por trabajo (<see cref="AlEmpezarIntento"/>) es la parte
/// que no es gratis: <see cref="IAlertaOperativa.IniciarAmbitoDeCaptura"/>
/// abre un ámbito de Sentry nuevo solo cuando cambia el <c>Guid</c> del
/// trabajo respecto a la última llamada — mientras siga siendo el mismo
/// (reintentos consecutivos del mismo documento), se reutiliza el ámbito
/// para que las migas de los intentos anteriores sigan vivas cuando el
/// intento que agota emite el evento. Sin esto, las migas de un documento
/// se mezclarían con las del anterior o el siguiente en el mismo ámbito
/// global de Sentry.
///
/// Vive en Application, no en <c>ProcesadorAnalisisDocumentoHostedService</c>
/// (Infrastructure) que la usa: solo depende de <see cref="IAlertaOperativa"/>
/// y de <see cref="TrabajoAnalisisDocumento"/> — es política de reintento,
/// no mecánica de sondeo — así que se puede probar sin contenedor DI ni
/// Postgres real.
/// </summary>
public sealed class SeguimientoReintentosAnalisisIa(IAlertaOperativa alertaOperativa) : IDisposable
{
    private static readonly string[] FallosDefinitivos =
        [nameof(FileNotFoundException), nameof(NotSupportedException), nameof(DocumentoSinTextoException)];

    private Guid? _trabajoIdEnCurso;
    private IDisposable? _ambitoCaptura;

    /// <summary>
    /// Se llama con CADA trabajo que se va a intentar, antes de ejecutarlo —
    /// abre un ámbito de captura nuevo (y cierra el anterior) solo cuando
    /// <paramref name="trabajoId"/> cambia respecto al último intento.
    /// </summary>
    public void AlEmpezarIntento(Guid trabajoId)
    {
        if (trabajoId == _trabajoIdEnCurso) return;

        _ambitoCaptura?.Dispose();
        _ambitoCaptura = alertaOperativa.IniciarAmbitoDeCaptura();
        _trabajoIdEnCurso = trabajoId;
    }

    /// <summary>
    /// Registra el fallo en <paramref name="trabajo"/> (<see cref="TrabajoAnalisisDocumento.RegistrarFalloDefinitivo"/>
    /// para <see cref="FileNotFoundException"/>, <see cref="NotSupportedException"/>, <see cref="DocumentoSinTextoException"/>
    /// o <see cref="LimiteLecturasDocumentoException"/>,
    /// <see cref="TrabajoAnalisisDocumento.RegistrarFallo"/> para cualquier otra excepción) y decide si genera el evento de Sentry
    /// ahora (fallo definitivo, o el trabajo acaba de agotar sus reintentos)
    /// o solo deja una miga de pan (todavía quedan reintentos).
    /// </summary>
    public void RegistrarFallo(TrabajoAnalisisDocumento trabajo, Exception excepcion)
    {
        var tipoExcepcion = excepcion.GetType().Name;
        // Los cuatro son definitivos para este encargo: repetir la lectura de un archivo ausente, un tipo de análisis
        // sin implementación o la lectura de un archivo sin texto da el mismo resultado, y a un Documento que agotó sus
        // lecturas no se le hacen más hasta que pasen las 24 horas (por eso ese no está en FallosDefinitivos: un listado de personal se puede volver a pedir).
        if (excepcion is FileNotFoundException or NotSupportedException or DocumentoSinTextoException or LimiteLecturasDocumentoException)
            trabajo.RegistrarFalloDefinitivo(tipoExcepcion);
        else
            trabajo.RegistrarFallo(tipoExcepcion);

        alertaOperativa.DejarMigaDePan(
            $"Intento {trabajo.Intentos}/{TrabajoAnalisisDocumento.MaximoIntentos} de {trabajo.Tipo} " +
            $"falló para el trabajo {trabajo.Id}: {tipoExcepcion}");
        // Agotar las lecturas del Documento es el tope haciendo su trabajo, no una avería que atender.
        if (trabajo.Estado == EstadoTrabajoAnalisisDocumento.Fallido && excepcion is not LimiteLecturasDocumentoException)
            alertaOperativa.CapturarExcepcionSinMensaje(excepcion, "DocumentosIa.AnalisisFallido");
    }

    /// <summary>
    /// ¿Se dio por fallido sin reintentarlo, porque repetirlo da lo mismo? Un análisis que agotó sus intentos no cuenta: no se
    /// sabe si volverá a fallar.
    /// </summary>
    public static bool FalloDefinitivamente(TrabajoAnalisisDocumento trabajo) =>
        trabajo.Estado == EstadoTrabajoAnalisisDocumento.Fallido && FallosDefinitivos.Contains(trabajo.UltimoError);

    public void Dispose() => _ambitoCaptura?.Dispose();
}
