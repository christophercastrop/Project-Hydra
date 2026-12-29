using CaeManager.Domain.Common;

namespace CaeManager.Application.DocumentosIa;

/// <summary>
/// Topes de las lecturas de documentos que se pagan a un proveedor de IA (decisión de Chris, 2026-12-26). Valen para todas las
/// vías que leen un documento, no solo para las que pide una persona: los aplica <see cref="IReservaLecturasIa"/> justo antes
/// de llamar al proveedor. Lo que sale de la caché documental o del parser local no se paga y no cuenta.
/// </summary>
public sealed class LimitesLecturasIaOptions
{
    public const string SeccionConfiguracion = "LecturasIa";

    /// <summary>
    /// Un mismo Documento se lee una vez y se repite como mucho tres en <see cref="Ventana"/>. Lo que aún no es un Documento
    /// (un adjunto por clasificar, un archivo antes del alta) se cuenta por su contenido.
    /// </summary>
    public const int MaximoPorDocumento = 1 + 3;

    /// <summary>Ventana móvil de los dos topes: no se renuevan a medianoche, así que no caben dos cupos seguidos.</summary>
    public static readonly TimeSpan Ventana = TimeSpan.FromHours(24);

    /// <summary>
    /// Lecturas de pago por Tenant propietario en <see cref="Ventana"/>. Cubre un día de trabajo alto (unas 1.000 altas de
    /// Documento al mes, con dos lecturas cada una) más un lote completo de la subida masiva.
    /// </summary>
    public int TopeDiarioPorTenant { get; set; } = 250;

    public bool EsValida() => TopeDiarioPorTenant > 0;
}

/// <summary>Los dos motivos por los que no se lee un documento sin haber llamado al proveedor.</summary>
public static class LimitesLecturasIa
{
    public const string CodigoDocumento = "LecturasIa.LimitePorDocumento";
    public const string CodigoTenant = "LecturasIa.TopeDiario";

    public static Error DelDocumento() => Error.Crear(
        CodigoDocumento,
        $"Este documento ya se ha leído {LimitesLecturasIaOptions.MaximoPorDocumento} veces en las últimas 24 horas. Vuelve a intentarlo más tarde o revísalo a mano.");

    public static Error DelTenant() => Error.Crear(
        CodigoTenant, "Se ha alcanzado el máximo de lecturas automáticas en 24 horas. Vuelve a intentarlo más tarde o revísalo a mano.");

    /// <summary>Los dos tienen un mensaje para la persona: dicen por qué no hay lectura automática y qué puede hacer.</summary>
    public static bool EsUnLimite(Error error) => error.Codigo is CodigoDocumento or CodigoTenant;

    /// <summary>
    /// Para los análisis en segundo plano: un tope no es un fallo del proveedor. El del Tenant aplaza el análisis y el del
    /// Documento lo termina.
    /// </summary>
    public static void LanzarSiEsUnLimite(Error error)
    {
        if (error.Codigo == CodigoTenant) throw new TopeDiarioLecturasIaException(error.Mensaje);
        if (error.Codigo == CodigoDocumento) throw new LimiteLecturasDocumentoException(error.Mensaje);
    }
}

/// <summary>El Tenant propietario agotó sus lecturas de pago: el análisis se hará cuando vuelva a haber cupo.</summary>
public sealed class TopeDiarioLecturasIaException(string mensaje) : Exception(mensaje);

/// <summary>El Documento agotó sus lecturas de pago: repetirlo ahora daría lo mismo. Un listado de personal puede volver a pedirse más tarde.</summary>
public sealed class LimiteLecturasDocumentoException(string mensaje) : Exception(mensaje);

/// <summary>Fallos de un proveedor de IA que con seguridad no se cobran.</summary>
public static class FallosIaSinCobro
{
    /// <summary>Fin del código de error de una petición que no salió o que el proveedor rechazó sin procesarla.</summary>
    public const string SufijoNoProcesada = ".NoProcesada";

    /// <summary>
    /// Sin clave no hay llamada, y lo que no se procesó no se factura. Cualquier otro fallo (error del servidor, tiempo agotado,
    /// conexión cortada, respuesta incompleta o ilegible) pudo cobrarse y cuenta como lectura.
    /// </summary>
    public static bool Es(Error error) =>
        error.Codigo.EndsWith(".NoConfigurado", StringComparison.Ordinal) || error.Codigo.EndsWith(SufijoNoProcesada, StringComparison.Ordinal);
}
