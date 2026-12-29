using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Lo común de abrir un PDF ajeno para los análisis (clasificarlo, sacar su texto, situar sus firmas), para las plantillas
/// (medirlo, leer sus campos, rellenarlo), los formularios de Centro y la firma en campo, y para convertir sus páginas en imagen: van al
/// proceso aparte (<see cref="ProcesoHerramientasPdf"/>) con un límite duro de memoria, de tiempo y de respuesta. Un PDF que
/// los pase agota ese proceso, y quien lo pidió recibe <see cref="ErroresLecturaPdf.LimiteSuperado"/>.
///
/// <para>
/// Tienen su propio turno, uno, aparte del de Unir, Dividir y las subidas: la cola de análisis lee en segundo plano, y si
/// compartieran turno, una subida se rechazaría cada vez que se está leyendo un documento. A cambio puede haber a la vez un
/// proceso de lectura y los de esas herramientas, cada uno con su límite.
/// </para>
///
/// Si el proceso no llegó a trabajar o lo mató el sistema, lanza <see cref="ProcesoPdfInterrumpidoException"/>: el PDF puede ser
/// bueno, así que no se da por demasiado complejo.
///
/// Sin turno a tiempo lanza <see cref="PresupuestoMemoriaAgotadoException"/>, transitorio, y si no consta que el proceso
/// terminara, <see cref="Application.HerramientasPdf.EntradaPdfRetenidaException"/>, como las demás herramientas.
/// </summary>
public sealed class LectorPdfEnProcesoAparte
{
    private static readonly CodigosProcesoAparte SinRespuesta = new(ErroresLecturaPdf.LimiteSuperado, ErroresLecturaPdf.LimiteSuperado);

    private static readonly CodigosProcesoAparte PlantillaNoValida = new(
        ErroresPlantillaPdf.ArchivoNoValido, ErroresPlantillaPdf.ArchivoNoValido, ErroresPlantillaPdf.TiempoAgotado);

    /// <summary>
    /// Códigos con los que acaba un proceso sin que lo decida el PDF: SIGKILL (137, el sistema sin memoria), SIGTERM (143), el
    /// anfitrión que no encuentra el runtime (150) y el tope de memoria que no se pudo poner. Un desbordamiento de pila o una
    /// reserva nativa que falla (134) y un acceso inválido (139) sí son del PDF.
    /// </summary>
    private static bool LoInterrumpioElSistema(SalidaProcesoAislado salida) =>
        salida is { Desenlace: DesenlaceProcesoAislado.Terminado, CodigoSalida: 137 or 143 or 150 or ProcesoHerramientasPdf.CodigoSinTopeDeMemoria };

    private readonly OpcionesProcesoHerramientasPdf _opciones;
    private readonly ILogger _logger;
    private readonly EjecutorProcesoHerramientasPdf _ejecutor;
    private readonly EjecutorProcesoHerramientasPdf _conversor;

    public LectorPdfEnProcesoAparte(OpcionesProcesoHerramientasPdf opciones, ILanzadorProcesoAislado lanzador,
        ILogger<LectorPdfEnProcesoAparte> logger, IAlertaOperativa alerta)
    {
        _opciones = opciones with { MemoriaMaximaBytes = opciones.MemoriaMaximaLecturaBytes };
        _logger = logger;
        const string alcance = "La lectura automática de PDF, las plantillas, los formularios de Centro, la firma en campo y las páginas en imagen";
        _ejecutor = new EjecutorProcesoHerramientasPdf(_opciones, Turno, lanzador, logger, alcance: alcance, alerta: alerta);
        // El mismo turno: nunca coinciden una lectura y una conversión, y su memoria no se suma.
        _conversor = new EjecutorProcesoHerramientasPdf(_opciones with { MemoriaTotalMaximaBytes = opciones.MemoriaTotalRasterizadoBytes },
            Turno, lanzador, logger, alcance: alcance, alerta: alerta);
    }

    internal LimitadorProcesosAislados Turno { get; } = new(1);

    internal Task<Result<T>> LeerAsync<T>(byte[] contenidoPdf, byte operacion, int maximoBytesRespuesta,
        Func<ReadOnlyMemory<byte>, Result<T>?> leer, string descripcion, CancellationToken cancellationToken) =>
        EjecutarAsync(_ejecutor, [contenidoPdf], operacion, _opciones.TiempoMaximoLectura, maximoBytesRespuesta, leer, descripcion,
            SinRespuesta, ProtocoloLecturaPdf.MensajeDe, cancellationToken);

    /// <param name="bloques">El PDF y, si la operación los lleva, sus parámetros.</param>
    internal Task<Result<T>> AbrirPlantillaAsync<T>(IReadOnlyList<byte[]> bloques, byte operacion, int maximoBytesRespuesta,
        Func<ReadOnlyMemory<byte>, Result<T>?> leer, string descripcion, CancellationToken cancellationToken) =>
        EjecutarAsync(_ejecutor, bloques, operacion, _opciones.TiempoMaximoLectura, maximoBytesRespuesta, leer, descripcion,
            PlantillaNoValida, ProtocoloPlantillaPdf.MensajeDePlantilla, cancellationToken);

    internal Task<Result<IReadOnlyList<Result<byte[]>>>> RasterizarAsync(byte[] contenidoPdf, IReadOnlyList<int> indices, int? anchoPixeles,
        CancellationToken cancellationToken) =>
        EjecutarAsync(_conversor, [contenidoPdf, ProtocoloPlantillaPdf.ParametrosRasterizado(indices, anchoPixeles)],
            ProtocoloProcesoHerramientasPdf.OperacionRasterizar, _opciones.TiempoMaximoRasterizado, ProtocoloPlantillaPdf.MaximoBytesPaginas,
            respuesta => ProtocoloPlantillaPdf.LeerPaginas(respuesta, indices.Count), "convertir páginas en imagen",
            SinRespuesta, ProtocoloLecturaPdf.MensajeDe, cancellationToken);

    private async Task<Result<T>> EjecutarAsync<T>(EjecutorProcesoHerramientasPdf ejecutor, IReadOnlyList<byte[]> bloques, byte operacion,
        TimeSpan tiempoMaximo, int maximoBytesRespuesta, Func<ReadOnlyMemory<byte>, Result<T>?> leer, string descripcion,
        CodigosProcesoAparte codigos, Func<string, string> mensajeDe, CancellationToken cancellationToken)
    {
        // Lo que el otro lado rechazaría por tamaño no se manda.
        if (bloques[0].Length > ProtocoloProcesoHerramientasPdf.MaximoBytesPdfLectura
            || bloques.Skip(1).Any(b => b.Length > ProtocoloProcesoHerramientasPdf.MaximoBytesParametros))
            return Result.Fallo<T>(Error.Crear(codigos.DemasiadoComplejo, mensajeDe(codigos.DemasiadoComplejo)));

        var salida = await ejecutor.EjecutarAsync(
            (entrada, token) => ProtocoloProcesoHerramientasPdf.EscribirPeticionAsync(entrada, operacion, bloques, token),
            tiempoMaximo, maximoBytesRespuesta, cancellationToken);

        if (LoInterrumpioElSistema(salida))
        {
            _logger.LogWarning("No se pudo {Operacion}: el sistema interrumpió el proceso aparte (código {Codigo}).", descripcion, salida.CodigoSalida);
            throw new ProcesoPdfInterrumpidoException();
        }

        var resultado = ejecutor.Traducir(salida, leer, descripcion, codigos, mensajeDe);
        if (resultado.EsFallido && resultado.Error.Codigo != codigos.DemasiadoComplejo)
            _logger.LogWarning("No se pudo {Operacion} ({Bytes} bytes): {Codigo}.", descripcion, bloques[0].Length, resultado.Error.Codigo);
        return resultado;
    }
}
