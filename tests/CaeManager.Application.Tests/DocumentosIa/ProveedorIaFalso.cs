using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.Tests.DocumentosIa;

public class ProveedorIaFalso(
    string codigo,
    CapacidadesProveedorIa capacidades,
    Result<TextoExtraccionDto>? resultadoTexto = null,
    Result<ExtraccionEstructuradaDto>? resultadoEstructurado = null,
    bool estaDisponible = true,
    Action? alExtraerTexto = null,
    Func<string, Result<ExtraccionEstructuradaDto>>? estructuradoPorTexto = null,
    Func<string, Result<TextoExtraccionDto>>? textoPorNombreArchivo = null,
    decimal? costeSiFalla = null) : IDocumentAIProvider
{
    public string Codigo => codigo;
    public CapacidadesProveedorIa Capacidades => capacidades;

    /// <summary>Disponible salvo que el test quiera justo lo contrario: un proveedor sin credencial al que el router no debe elegir.</summary>
    public bool EstaDisponible => estaDisponible;

    public int VecesLlamadoParaTexto { get; private set; }
    public int VecesLlamadoParaEstructurado { get; private set; }
    public string? UltimoTextoRecibidoParaEstructurar { get; private set; }

    /// <summary>Nombre del archivo de cada llamada de OCR, en orden: las páginas rasterizadas llegan como «pagina-N.png».</summary>
    public List<string> NombresArchivoRecibidosParaTexto { get; } = [];

    public Task<Result<TextoExtraccionDto>> ExtraerTextoAsync(byte[] contenidoArchivo, string nombreArchivo, CancellationToken cancellationToken = default, Action<decimal>? alCobrarSinResultado = null)
    {
        VecesLlamadoParaTexto++;
        // Gancho para observar el ESTADO del pipeline en mitad del bucle de
        // OCR — es lo que permite comprobar que el router rasteriza y envía
        // página a página en vez de rasterizarlas todas primero.
        alExtraerTexto?.Invoke();
        NombresArchivoRecibidosParaTexto.Add(nombreArchivo);
        return Task.FromResult(ConCoste(
            textoPorNombreArchivo?.Invoke(nombreArchivo) ?? resultadoTexto ?? Result.Exito(new TextoExtraccionDto("texto falso")), alCobrarSinResultado));
    }

    public Task<Result<ExtraccionEstructuradaDto>> ExtraerEstructuradoAsync(string texto, string tipoEsperado, CancellationToken cancellationToken = default, Action<decimal>? alCobrarSinResultado = null)
    {
        VecesLlamadoParaEstructurado++;
        UltimoTextoRecibidoParaEstructurar = texto;
        return Task.FromResult(ConCoste(
            estructuradoPorTexto?.Invoke(texto) ?? resultadoEstructurado
                ?? Result.Exito(new ExtraccionEstructuradaDto(tipoEsperado, new Dictionary<string, string?>(), 99, null)), alCobrarSinResultado));
    }

    /// <summary>Como un proveedor real: una respuesta de pago que no sirve se comunica aparte del resultado.</summary>
    private Result<T> ConCoste<T>(Result<T> resultado, Action<decimal>? alCobrarSinResultado)
    {
        if (resultado.EsFallido && costeSiFalla is { } coste)
            alCobrarSinResultado?.Invoke(coste);
        return resultado;
    }
}
